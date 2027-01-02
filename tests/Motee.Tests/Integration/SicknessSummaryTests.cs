using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Organisation;
using Motee.Application.Sickness;
using Motee.Domain.Authorization;
using Motee.Domain.Compensation;
using Motee.Domain.Employees;
using Motee.Domain.Sickness;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// The absence figures: the window they are asked about, how they divide by department,
// and what the absence cost.
//
// The summary answered one question — "since this date, for everybody I can see" — and
// the screens above it needed five. There was no end to the window, so an absence booked
// for next month counted as an episode already lost and dragged the average spell length
// below zero; no way to ask about one department or one site; nothing about cost; and no
// breakdown by month or by reason.
//
// Two of these deserve saying out loud, because both are places a figure can be quietly
// wrong rather than obviously missing:
//
//   · The cost comes from the sick-pay engine, not from an average day rate. An estimate
//     would give payroll one number and the absence report another, and the report would
//     be the one quoted in the meeting.
//   · The breakdown by reason is clinical data. It comes back only to a caller who may
//     read medical detail — the same rule the record read applies — and is withheld
//     whole rather than sent empty, because empty reads as "nothing was recorded".
//
// Written before the figures.
[Collection(PostgresCollection.Name)]
public class SicknessSummaryTests(PostgresFixture fixture)
{
    // After 6 April 2026, so the statutory rate in force is the Employment Rights Act
    // one: no waiting days, no earnings floor.
    private static readonly DateOnly Today = new(2026, 12, 1);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _engineeringId;
    private Guid _salesId;

    private Guid _lagosId;
    private Guid _abujaId;

    // Engineering: Ben and Chidi. Sales: Dele.
    private Guid _benId;
    private Guid _chidiId;
    private Guid _deleId;

    private async Task<ServiceProvider> ArrangeAsync()
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "ada@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",

            // GB, because statutory sick pay is a British thing and the cost figures are
            // the point of half this file.
            CountryCode = "GB",
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        IDepartmentService departments = Resolve<IDepartmentService>(provider);

        _engineeringId = (await departments
            .CreateAsync(new DepartmentRequest { Name = "Engineering", Code = "ENG" }))
            .Department!.Id;

        _salesId = (await departments
            .CreateAsync(new DepartmentRequest { Name = "Sales", Code = "SAL" }))
            .Department!.Id;

        IBranchService branches = Resolve<IBranchService>(provider);

        _lagosId = (await branches
            .CreateAsync(new BranchRequest { Name = "Lagos", Code = "LOS" }))
            .Branch!.Id;

        _abujaId = (await branches
            .CreateAsync(new BranchRequest { Name = "Abuja", Code = "ABV" }))
            .Branch!.Id;

        _benId = Guid.NewGuid();
        _chidiId = Guid.NewGuid();
        _deleId = Guid.NewGuid();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            seed.Employees.Add(Person(_benId, "Ben", _engineeringId, _lagosId));
            seed.Employees.Add(Person(_chidiId, "Chidi", _engineeringId, _abujaId));
            seed.Employees.Add(Person(_deleId, "Dele", _salesId, _lagosId));

            // £26,000 a year is £500 a week over a five-day week, so a full-pay day is
            // £100 and every amount below is one somebody can check in their head.
            seed.SalaryChanges.Add(Salary(_benId));
            seed.SalaryChanges.Add(Salary(_chidiId));
            seed.SalaryChanges.Add(Salary(_deleId));

            // The real UK calendar would otherwise make a spell's length depend on when
            // the suite runs. The holiday rules have their own tests.
            seed.PublicHolidays.RemoveRange(seed.PublicHolidays);

            await seed.SaveChangesAsync();
        }

        return provider;
    }

    private Employee Person(Guid id, string first, Guid departmentId, Guid branchId) => new()
    {
        Id = id,
        TenantId = _tenantId,
        FirstName = first,
        LastName = "Adeyemi",
        Email = $"{first.ToLowerInvariant()}@acme.com",
        DepartmentId = departmentId,
        BranchId = branchId,
        Status = EmployeeStatus.Active,
        StartDate = new DateOnly(2018, 3, 1),
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private SalaryChange Salary(Guid employeeId) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = _tenantId,
        EmployeeId = employeeId,
        NewAmount = 26000m,
        Currency = "GBP",
        Period = SalaryPeriod.Yearly,
        EffectiveDate = new DateOnly(2018, 3, 1),
        ChangeType = SalaryChangeType.Starting,
        Status = SalaryChangeStatus.Approved,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static ISicknessService Sickness(ServiceProvider provider) =>
        Resolve<ISicknessService>(provider);

    private static Task<SicknessSummaryDto> SummaryAsync(
        ServiceProvider provider,
        SicknessSummaryQuery? query = null,
        Viewer? viewer = null,
        bool medical = false) =>
        Sickness(provider).SummaryAsync(
            query ?? new SicknessSummaryQuery(), viewer ?? Viewer.Everything, medical);

    // Written straight in, like the pay tests: the arrangement here is about dates and
    // departments, and going through the reporting rules would mean satisfying the
    // overlap and evidence checks for every fixture.
    private async Task AbsentAsync(
        Guid employeeId,
        string start,
        string? end = null,
        SicknessReason reason = SicknessReason.ColdOrFlu,
        SicknessApprovalStatus status = SicknessApprovalStatus.Approved)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.SicknessRecords.Add(new SicknessRecord
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId,
            StartDate = DateOnly.Parse(start),
            EndDate = end is null ? null : DateOnly.Parse(end),
            StartPortion = DayPortion.Full,
            EndPortion = DayPortion.Full,
            Reason = reason,
            ApprovalStatus = status,
            AbsenceState = end is null ? AbsenceState.Ongoing : AbsenceState.Returned,
            NotifiedAt = _clock.GetUtcNow(),
            ReportedAt = _clock.GetUtcNow(),
            CreatedAt = _clock.GetUtcNow(),
            UpdatedAt = _clock.GetUtcNow(),
        });

        await seed.SaveChangesAsync();
    }

    private async Task EnrolEverybodyAsync(ServiceProvider provider)
    {
        ISicknessSchemeService schemes = Resolve<ISicknessSchemeService>(provider);

        SicknessSchemeResult created = await schemes.CreateAsync(new SicknessSchemeRequest
        {
            Name = "Company Sick Pay",
            Status = SicknessSchemeStatus.Active,
            Period = EntitlementPeriod.Rolling,
            RollingMonths = 12,
            Unit = EntitlementUnit.ContractedDays,
            FullTimeDaysPerWeek = 5,
            FullTimeWeeklyHours = 40,
            ApplyStatutory = true,
            ExportToPayroll = true,
            PayrollCode = "OSP",
            Steps =
            [
                new SicknessSchemeStep
                {
                    Label = "Sick at full pay", Amount = 40, PayPercent = 100,
                },
            ],
        });

        Assert.True(created.Succeeded, $"{created.Outcome} {created.Offending}");

        foreach (Guid employeeId in new[] { _benId, _chidiId, _deleId })
        {
            SicknessSchemeResult assigned = await schemes.AssignAsync(
                new AssignSicknessSchemeRequest
                {
                    EmployeeId = employeeId,
                    SchemeId = created.Scheme!.Id,
                    EffectiveFrom = new DateOnly(2024, 1, 1),
                });

            Assert.True(assigned.Succeeded, assigned.Outcome.ToString());
        }
    }

    private static SicknessDepartmentDto Row(SicknessSummaryDto summary, string name) =>
        Assert.Single(summary.ByDepartment, row => row.Name == name);

    // ── the window ──────────────────────────────────────────────────────────

    // The bug the end date fixes, not just a feature. With no upper bound an absence
    // booked for next month was counted as an episode now, and its spell length came out
    // negative — a spell is measured to today, and today was before it started.
    [SkippableFact]
    public async Task AnAbsenceBookedForNextMonthIsNotCountedAsLostAlready()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // Today is 1 December 2026.
        await AbsentAsync(_benId, "2026-11-23", "2026-11-27");
        await AbsentAsync(_chidiId, "2027-02-01", "2027-02-05");

        SicknessSummaryDto summary = await SummaryAsync(provider);

        Assert.Equal(1, summary.Episodes);
        Assert.Equal(5m, summary.DaysLost);
        Assert.Equal(5m, summary.AverageSpellDays);
    }

    [SkippableFact]
    public async Task TheWindowHasBothEndsAndAnAbsenceOutsideItIsNotCounted()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsentAsync(_benId, "2026-01-05", "2026-01-09");
        await AbsentAsync(_chidiId, "2026-06-01", "2026-06-05");
        await AbsentAsync(_deleId, "2026-11-02", "2026-11-06");

        SicknessSummaryDto summary = await SummaryAsync(provider, new SicknessSummaryQuery
        {
            From = new DateOnly(2026, 4, 1),
            To = new DateOnly(2026, 9, 30),
        });

        Assert.Equal(1, summary.Episodes);
        Assert.Equal(5m, summary.DaysLost);
        Assert.Equal(new DateOnly(2026, 4, 1), summary.From);
        Assert.Equal(new DateOnly(2026, 9, 30), summary.To);
    }

    // Overlap at both ends, matching the register: a spell that began before the window
    // and ran into it is absence inside it.
    [SkippableFact]
    public async Task AbsenceStraddlingTheWindowIsInside()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsentAsync(_benId, "2026-03-30", "2026-04-03");

        SicknessSummaryDto summary = await SummaryAsync(provider, new SicknessSummaryQuery
        {
            From = new DateOnly(2026, 4, 1),
            To = new DateOnly(2026, 9, 30),
        });

        Assert.Equal(1, summary.Episodes);

        // Whole, not clipped: the figures are about absences, and half an absence is not
        // one. Which is why the months below still add up to it.
        Assert.Equal(5m, summary.DaysLost);
        Assert.Equal(5m, summary.DaysByMonth.Sum(month => month.Days));
    }

    // ── narrowing to a department or a site ─────────────────────────────────

    [SkippableFact]
    public async Task TheFiguresCanBeNarrowedToOneDepartment()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsentAsync(_benId, "2026-11-02", "2026-11-06");
        await AbsentAsync(_deleId, "2026-11-02", "2026-11-06");

        SicknessSummaryDto summary = await SummaryAsync(provider, new SicknessSummaryQuery
        {
            DepartmentId = _engineeringId,
        });

        Assert.Equal(1, summary.Episodes);
        Assert.Equal(5m, summary.DaysLost);

        // And the only row is the department that was asked for.
        Assert.Equal("Engineering", Assert.Single(summary.ByDepartment).Name);
    }

    [SkippableFact]
    public async Task TheFiguresCanBeNarrowedToOneSite()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // Ben is in Lagos, Chidi in Abuja, both in Engineering.
        await AbsentAsync(_benId, "2026-11-02", "2026-11-06");
        await AbsentAsync(_chidiId, "2026-11-02", "2026-11-06");

        SicknessSummaryDto summary = await SummaryAsync(provider, new SicknessSummaryQuery
        {
            BranchId = _abujaId,
        });

        Assert.Equal(1, summary.Episodes);
        Assert.Equal(5m, summary.DaysLost);
        Assert.Equal("Engineering", Row(summary, "Engineering").Name);
    }

    [SkippableFact]
    public async Task ADepartmentAndASiteNarrowTogetherRatherThanEitherWinning()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsentAsync(_benId, "2026-11-02", "2026-11-06");
        await AbsentAsync(_chidiId, "2026-11-02", "2026-11-06");
        await AbsentAsync(_deleId, "2026-11-02", "2026-11-06");

        // Engineering in Lagos is Ben alone.
        SicknessSummaryDto summary = await SummaryAsync(provider, new SicknessSummaryQuery
        {
            DepartmentId = _engineeringId,
            BranchId = _lagosId,
        });

        Assert.Equal(1, summary.Episodes);
        Assert.Equal(5m, summary.DaysLost);
    }

    // ── the same figures per department ─────────────────────────────────────

    [SkippableFact]
    public async Task TheDepartmentRowsAddUpToTheTotalAboveThem()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsentAsync(_benId, "2026-11-02", "2026-11-06");
        await AbsentAsync(_chidiId, "2026-11-09", "2026-11-10");
        await AbsentAsync(_deleId, "2026-11-02", "2026-11-03");

        SicknessSummaryDto summary = await SummaryAsync(provider);

        Assert.Equal(summary.Episodes, summary.ByDepartment.Sum(row => row.Episodes));
        Assert.Equal(summary.DaysLost, summary.ByDepartment.Sum(row => row.DaysLost));
        Assert.Equal(summary.People, summary.ByDepartment.Sum(row => row.People));

        Assert.Equal(7m, Row(summary, "Engineering").DaysLost);
        Assert.Equal(2m, Row(summary, "Sales").DaysLost);
    }

    // The department that has had no absence at all is the one somebody is looking for,
    // and a missing row reads as a department that does not exist.
    [SkippableFact]
    public async Task ADepartmentWithNobodyOffIsStillListedAtZero()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsentAsync(_benId, "2026-11-02", "2026-11-06");

        SicknessDepartmentDto sales = Row(await SummaryAsync(provider), "Sales");

        Assert.Equal(0, sales.Episodes);
        Assert.Equal(0m, sales.DaysLost);
        Assert.Equal(0m, sales.AbsenceRatePercent);
        Assert.Equal(0m, sales.Cost.Total);
        Assert.Empty(sales.DaysByMonth);
    }

    [SkippableFact]
    public async Task PeopleInNoDepartmentAreARowOfTheirOwnSoTheRowsAddUp()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            Employee dele = await seed.Employees.SingleAsync(
                employee => employee.Id == _deleId);

            dele.DepartmentId = null;

            await seed.SaveChangesAsync();
        }

        await AbsentAsync(_benId, "2026-11-02", "2026-11-06");
        await AbsentAsync(_deleId, "2026-11-02", "2026-11-03");

        SicknessSummaryDto summary = await SummaryAsync(provider);

        Assert.Equal(2m, Row(summary, "No department").DaysLost);
        Assert.Equal(summary.DaysLost, summary.ByDepartment.Sum(row => row.DaysLost));
    }

    // Against the department's own headcount, not the company's. Engineering is two
    // people, so one of them off for a week is a far bigger share than the company's.
    [SkippableFact]
    public async Task EachDepartmentsRateIsAgainstItsOwnHeadcount()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsentAsync(_benId, "2026-11-02", "2026-11-06");

        SicknessSummaryDto summary = await SummaryAsync(provider, new SicknessSummaryQuery
        {
            // Five working days in the window, all of them Ben's.
            From = new DateOnly(2026, 11, 2),
            To = new DateOnly(2026, 11, 6),
        });

        // Three people × five days available, five lost.
        Assert.Equal(33.3m, summary.AbsenceRatePercent);

        // Two people × five days available, five lost.
        Assert.Equal(50m, Row(summary, "Engineering").AbsenceRatePercent);
        Assert.Equal(0m, Row(summary, "Sales").AbsenceRatePercent);
    }

    // ── cost ────────────────────────────────────────────────────────────────

    // From the sick-pay engine, which knows the earnings, the scheme steps and the
    // statutory floor. A full-pay week on £500 a week is £500.
    [SkippableFact]
    public async Task TheCostComesFromThePayEngineRatherThanAnEstimate()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await EnrolEverybodyAsync(provider);

        await AbsentAsync(_benId, "2026-11-02", "2026-11-06");

        SicknessSummaryDto summary = await SummaryAsync(provider, new SicknessSummaryQuery
        {
            From = new DateOnly(2026, 11, 1),
            To = new DateOnly(2026, 11, 30),
        });

        Assert.Equal("GBP", summary.Currency);
        Assert.Equal(500m, summary.Cost.CompanyAmount);
        Assert.Equal(500m, summary.Cost.Total);
        Assert.Equal(5m, summary.Cost.DaysPaid);
    }

    [SkippableFact]
    public async Task TheDepartmentCostsAddUpToTheTotalCost()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();
        await EnrolEverybodyAsync(provider);

        await AbsentAsync(_benId, "2026-11-02", "2026-11-06");
        await AbsentAsync(_deleId, "2026-11-02", "2026-11-03");

        SicknessSummaryDto summary = await SummaryAsync(provider, new SicknessSummaryQuery
        {
            From = new DateOnly(2026, 11, 1),
            To = new DateOnly(2026, 11, 30),
        });

        Assert.Equal(700m, summary.Cost.Total);
        Assert.Equal(500m, Row(summary, "Engineering").Cost.Total);
        Assert.Equal(200m, Row(summary, "Sales").Cost.Total);
        Assert.Equal(summary.Cost.Total, summary.ByDepartment.Sum(row => row.Cost.Total));
    }

    // Nobody on a scheme and no statutory rate to fall back on still answers, with the
    // days lost intact. A company that has not set its schemes up should see its absence
    // figures, not an error.
    [SkippableFact]
    public async Task AbsenceWithNoSchemeBehindItCostsNothingRatherThanFailing()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsentAsync(_benId, "2026-11-02", "2026-11-06");

        SicknessSummaryDto summary = await SummaryAsync(provider, new SicknessSummaryQuery
        {
            From = new DateOnly(2026, 11, 1),
            To = new DateOnly(2026, 11, 30),
        });

        Assert.Equal(5m, summary.DaysLost);
        Assert.Equal(0m, summary.Cost.CompanyAmount);
    }

    // ── by month ────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task DaysLostAreSplitAcrossTheMonthsTheyFallIn()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        // Monday 26 October to Friday 6 November: one week in each month.
        await AbsentAsync(_benId, "2026-10-26", "2026-11-06");

        SicknessSummaryDto summary = await SummaryAsync(provider);

        Assert.Equal(10m, summary.DaysLost);

        Assert.Equal(
            5m, Assert.Single(summary.DaysByMonth, month => month.Month == "2026-10").Days);

        Assert.Equal(
            5m, Assert.Single(summary.DaysByMonth, month => month.Month == "2026-11").Days);
    }

    [SkippableFact]
    public async Task TheMonthsAlwaysAddUpToTheDaysLost()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsentAsync(_benId, "2026-10-26", "2026-11-06");
        await AbsentAsync(_chidiId, "2026-09-28", "2026-09-30");
        await AbsentAsync(_deleId, "2026-11-30", "2026-12-01");

        SicknessSummaryDto summary = await SummaryAsync(provider);

        Assert.Equal(summary.DaysLost, summary.DaysByMonth.Sum(month => month.Days));
    }

    [SkippableFact]
    public async Task TheMonthsComeBackInOrderWithALabelForAnAxis()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsentAsync(_benId, "2026-11-02", "2026-11-06");
        await AbsentAsync(_chidiId, "2026-09-28", "2026-09-30");

        SicknessSummaryDto summary = await SummaryAsync(provider);

        Assert.Equal(
            ["2026-09", "2026-11"], [.. summary.DaysByMonth.Select(month => month.Month)]);

        Assert.Equal("Sep 2026", summary.DaysByMonth[0].Label);
    }

    // ── by reason ───────────────────────────────────────────────────────────

    // Clinical data. The same rule the record read applies: a manager who sees that
    // somebody was off does not thereby see that it was a mental-health absence.
    [SkippableFact]
    public async Task TheBreakdownByReasonIsWithheldFromACallerWhoMayNotReadMedicalDetail()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsentAsync(_benId, "2026-11-02", "2026-11-06", SicknessReason.MentalHealth);

        SicknessSummaryDto summary = await SummaryAsync(provider, medical: false);

        // Null, not empty: empty would read as "no absence had a reason recorded".
        Assert.Null(summary.DaysByReason);
        Assert.All(summary.ByDepartment, row => Assert.Null(row.DaysByReason));

        // And everything that is not clinical still comes back.
        Assert.Equal(5m, summary.DaysLost);
    }

    [SkippableFact]
    public async Task TheBreakdownByReasonCountsDaysAndEpisodesForACallerWhoMay()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsentAsync(_benId, "2026-11-02", "2026-11-06", SicknessReason.MentalHealth);
        await AbsentAsync(_chidiId, "2026-11-09", "2026-11-10", SicknessReason.ColdOrFlu);
        await AbsentAsync(_deleId, "2026-11-09", "2026-11-09", SicknessReason.ColdOrFlu);

        SicknessSummaryDto summary = await SummaryAsync(provider, medical: true);

        Assert.NotNull(summary.DaysByReason);

        SicknessReasonDto mental = Assert.Single(
            summary.DaysByReason, entry => entry.Reason == SicknessReason.MentalHealth);

        Assert.Equal("Mental health", mental.Label);
        Assert.Equal(1, mental.Episodes);
        Assert.Equal(5m, mental.Days);

        SicknessReasonDto cold = Assert.Single(
            summary.DaysByReason, entry => entry.Reason == SicknessReason.ColdOrFlu);

        Assert.Equal(2, cold.Episodes);
        Assert.Equal(3m, cold.Days);

        // Most days first, because the first question anybody asks is what the big one is.
        Assert.Equal(SicknessReason.MentalHealth, summary.DaysByReason[0].Reason);
    }

    [SkippableFact]
    public async Task EachDepartmentGetsItsOwnBreakdownByReason()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsentAsync(_benId, "2026-11-02", "2026-11-06", SicknessReason.MentalHealth);
        await AbsentAsync(_deleId, "2026-11-09", "2026-11-10", SicknessReason.Migraine);

        SicknessSummaryDto summary = await SummaryAsync(provider, medical: true);

        Assert.Equal(
            SicknessReason.MentalHealth,
            Assert.Single(Row(summary, "Engineering").DaysByReason!).Reason);

        Assert.Equal(
            SicknessReason.Migraine,
            Assert.Single(Row(summary, "Sales").DaysByReason!).Reason);
    }

    // ── who the caller can see ──────────────────────────────────────────────

    [SkippableFact]
    public async Task ADepartmentScopedCallerGetsTheirOwnDepartmentsRowOnly()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsentAsync(_benId, "2026-11-02", "2026-11-06");
        await AbsentAsync(_deleId, "2026-11-02", "2026-11-06");

        SicknessSummaryDto summary = await SummaryAsync(
            provider, viewer: Viewer.Of(DataScope.Departments(_engineeringId), _benId));

        Assert.Equal(1, summary.Episodes);
        Assert.Equal(5m, summary.DaysLost);
        Assert.Equal("Engineering", Assert.Single(summary.ByDepartment).Name);
    }

    [SkippableFact]
    public async Task ACallerWhoReachesNobodyGetsZeroesRatherThanTheCompany()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsentAsync(_benId, "2026-11-02", "2026-11-06");

        SicknessSummaryDto summary = await SummaryAsync(provider, viewer: Viewer.Nobody);

        Assert.Equal(0, summary.Episodes);
        Assert.Equal(0m, summary.DaysLost);
        Assert.Equal(0m, summary.Cost.Total);
        Assert.Empty(summary.ByDepartment);
    }

    // ── what was already there ──────────────────────────────────────────────

    // An absence still waiting for a decision counts towards the days lost — somebody is
    // off whether or not HR has pressed the button — and is counted separately so the
    // screen can chase it. Adding the new figures must not have moved this.
    [SkippableFact]
    public async Task AnAbsenceAwaitingADecisionIsCountedAndFlagged()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);
        await using ServiceProvider provider = await ArrangeAsync();

        await AbsentAsync(
            _benId,
            "2026-11-02",
            "2026-11-06",
            status: SicknessApprovalStatus.AwaitingApproval);

        SicknessSummaryDto summary = await SummaryAsync(provider);

        Assert.Equal(1, summary.Episodes);
        Assert.Equal(5m, summary.DaysLost);
        Assert.Equal(1, summary.AwaitingApproval);
        Assert.Equal(1, Row(summary, "Engineering").AwaitingApproval);
    }
}
