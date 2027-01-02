using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Sickness;
using Motee.Domain.Authorization;
using Motee.Domain.Compensation;
using Motee.Domain.Employees;
using Motee.Domain.Sickness;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Sick pay: what an absence is worth, and what a month of them costs payroll.
//
// The frontend was working all of this out in the browser, statutory rates included, and
// had put its monthly download on hold because people could have been paid from a figure
// no server had ever agreed to. The arithmetic is unit tested in SickPayTests; this file
// is about everything the service has to get right around it — whose salary answered,
// which scheme was in force, who the caller may see, and what payroll is allowed to
// download.
//
// Three of these are places a payroll figure can be quietly wrong rather than obviously
// missing:
//
//   · The period export names people and amounts, so it is narrowed to the caller's
//     reach. A manager running it should get their team, not the company's payroll.
//   · A scheme the company does not send to payroll is left out of the export, but
//     somebody on no scheme at all stays in — statutory pay is owed regardless.
//   · An absence out of reach reads as not found, not as refused.
[Collection(PostgresCollection.Name)]
public class SickPayServiceTests(PostgresFixture fixture)
{
    // After 6 April 2026, so the seeded rate in force is the Employment Rights Act
    // version: no waiting days, no earnings floor, capped at 80% of normal earnings.
    private static readonly DateOnly Pinned = new(2026, 12, 1);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _employeeId;
    private Guid _colleagueId;

    private async Task<ServiceProvider> ArrangeAsync(string countryCode = "GB")
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "ada@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = countryCode,
        });

        Assert.True(registration.Succeeded, string.Join("; ", registration.Errors));

        _tenantId = registration.TenantId;

        ServiceProvider provider = fixture.BuildProvider(
            services => services.AddSingleton<TimeProvider>(_clock));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = _tenantId;

        await using (MoteeDbContext seed = fixture.CreateContext(_tenantId))
        {
            _employeeId = Guid.NewGuid();
            _colleagueId = Guid.NewGuid();

            seed.Employees.Add(Person(_employeeId, "Ben", "Adeyemi", "E-001"));
            seed.Employees.Add(Person(_colleagueId, "Chidi", "Nwosu", "E-002"));

            // £26,000 a year is £500 a week over a five-day week, so a full-pay day is
            // £100 and every figure below is one somebody can check in their head.
            seed.SalaryChanges.Add(Salary(_employeeId, 26000m));
            seed.SalaryChanges.Add(Salary(_colleagueId, 26000m));

            // The real UK calendar would otherwise make a spell's cost depend on when the
            // suite runs. The holiday rules have their own unit tests.
            seed.PublicHolidays.RemoveRange(seed.PublicHolidays);

            await seed.SaveChangesAsync();
        }

        return provider;
    }

    private Employee Person(Guid id, string first, string last, string number) => new()
    {
        Id = id,
        TenantId = _tenantId,
        FirstName = first,
        LastName = last,
        Email = $"{first.ToLowerInvariant()}@acme.com",
        EmployeeNumber = number,
        Status = EmployeeStatus.Active,
        StartDate = new DateOnly(2018, 3, 1),
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private SalaryChange Salary(Guid employeeId, decimal yearly) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = _tenantId,
        EmployeeId = employeeId,
        NewAmount = yearly,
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

    private static SicknessSchemeRequest Scheme(
        string name = "Enhanced Company Sick Pay",
        decimal fullPayDays = 22,
        decimal halfPayDays = 22,
        bool exportToPayroll = true,
        string? payrollCode = "OSP",
        IReadOnlyList<SicknessSchemeStep>? steps = null) => new()
        {
            Name = name,
            Status = SicknessSchemeStatus.Active,
            Period = EntitlementPeriod.Rolling,
            RollingMonths = 12,
            Unit = EntitlementUnit.ContractedDays,
            FullTimeDaysPerWeek = 5,
            FullTimeWeeklyHours = 40,
            ApplyStatutory = true,
            ExportToPayroll = exportToPayroll,
            PayrollCode = payrollCode,
            Steps = steps ??
            [
                new SicknessSchemeStep
                {
                    Label = "Sick at full pay", Amount = fullPayDays, PayPercent = 100,
                },
                new SicknessSchemeStep
                {
                    Label = "Sick at half pay", Amount = halfPayDays, PayPercent = 50,
                },
            ],
        };

    private async Task EnrolAsync(
        ServiceProvider provider,
        SicknessSchemeRequest request,
        Guid? employeeId = null)
    {
        SicknessSchemeResult created = await Resolve<ISicknessSchemeService>(provider)
            .CreateAsync(request);

        Assert.True(created.Succeeded, $"{created.Outcome} {created.Offending}");

        SicknessSchemeResult assigned = await Resolve<ISicknessSchemeService>(provider)
            .AssignAsync(new AssignSicknessSchemeRequest
            {
                EmployeeId = employeeId ?? _employeeId,
                SchemeId = created.Scheme!.Id,
                EffectiveFrom = new DateOnly(2024, 1, 1),
            });

        Assert.True(assigned.Succeeded, assigned.Outcome.ToString());
    }

    private async Task<Guid> AbsentAsync(
        string start,
        string end,
        Guid? employeeId = null)
    {
        Guid id = Guid.NewGuid();

        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.SicknessRecords.Add(new SicknessRecord
        {
            Id = id,
            TenantId = _tenantId,
            EmployeeId = employeeId ?? _employeeId,
            StartDate = DateOnly.Parse(start),
            EndDate = DateOnly.Parse(end),
            StartPortion = DayPortion.Full,
            EndPortion = DayPortion.Full,
            ApprovalStatus = SicknessApprovalStatus.Approved,
            AbsenceState = AbsenceState.Returned,
            NotifiedAt = DateTimeOffset.UtcNow,
            ReportedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();

        return id;
    }

    // ── one absence ─────────────────────────────────────────────────────────

    // A working week off on full pay: five days at £100, and the weekend is not priced at
    // all rather than priced at nothing.
    [SkippableFact]
    public async Task AnAbsenceIsPricedDayByDay()
    {
        ServiceProvider provider = await ArrangeAsync();
        await EnrolAsync(provider, Scheme());
        Guid absence = await AbsentAsync("2026-06-01", "2026-06-07");

        AbsenceSickPayDto? pay = await Resolve<ISickPayService>(provider)
            .ForAbsenceAsync(absence, Viewer.Everything);

        Assert.NotNull(pay);
        Assert.Equal(5, pay.Days.Count);
        Assert.Equal(500m, pay.CompanyTotal);
        Assert.Equal(5m, pay.DaysPaid);
        Assert.Equal(500m, pay.WeeklyEarnings);
        Assert.Equal("GBP", pay.Currency);
        Assert.Equal("Enhanced Company Sick Pay", pay.SchemeName);
        Assert.Equal("OSP", pay.PayrollCode);
        Assert.Equal("E-001", pay.EmployeeNumber);
        Assert.All(pay.Days, day => Assert.Equal("Sick at full pay", day.StepLabel));
    }

    // Statutory pay counts towards what the company owes, so a full-pay day that
    // comfortably beats it adds nothing on top.
    [SkippableFact]
    public async Task AFullPayDayOwesNoStatutoryPayOnTopOfIt()
    {
        ServiceProvider provider = await ArrangeAsync();
        await EnrolAsync(provider, Scheme());
        Guid absence = await AbsentAsync("2026-06-01", "2026-06-07");

        AbsenceSickPayDto? pay = await Resolve<ISickPayService>(provider)
            .ForAbsenceAsync(absence, Viewer.Everything);

        Assert.Equal(0m, pay!.StatutoryTotal);
    }

    // Nobody is enrolled on the scheme a company is seeded with, which is deliberate. On
    // no scheme they get statutory pay alone — £123.25 a week over five days — and the
    // answer says so rather than reading as an error.
    [SkippableFact]
    public async Task SomebodyOnNoSchemeIsPaidStatutorySickPayAlone()
    {
        ServiceProvider provider = await ArrangeAsync();
        Guid absence = await AbsentAsync("2026-06-01", "2026-06-07");

        AbsenceSickPayDto? pay = await Resolve<ISickPayService>(provider)
            .ForAbsenceAsync(absence, Viewer.Everything);

        Assert.NotNull(pay);
        Assert.Null(pay.SchemeName);
        Assert.False(pay.Eligible);
        Assert.Equal("Not enrolled on a sick pay scheme.", pay.Reason);
        Assert.Equal(0m, pay.CompanyTotal);
        Assert.Equal(123.25m, pay.StatutoryTotal);
        Assert.All(pay.Days, day => Assert.Equal(24.65m, day.StatutoryAmount));
    }

    // Every day carries the sentence behind its figure, so whoever fields the query about
    // a payslip can read the reason out rather than reconstruct it.
    [SkippableFact]
    public async Task EveryDaySaysWhyItPaysWhatItPays()
    {
        ServiceProvider provider = await ArrangeAsync();
        await EnrolAsync(provider, Scheme());
        Guid absence = await AbsentAsync("2026-06-01", "2026-06-07");

        AbsenceSickPayDto? pay = await Resolve<ISickPayService>(provider)
            .ForAbsenceAsync(absence, Viewer.Everything);

        Assert.All(pay!.Days, day => Assert.Contains(
            "Enhanced Company Sick Pay: Sick at full pay.",
            day.Basis,
            StringComparison.Ordinal));
    }

    // Out of reach reads as not found, the same answer as an absence that does not exist.
    // A refusal would confirm that the id is real, which is itself a fact about somebody's
    // sickness.
    [SkippableFact]
    public async Task AnAbsenceOutOfReachIsNotFoundRatherThanForbidden()
    {
        ServiceProvider provider = await ArrangeAsync();
        await EnrolAsync(provider, Scheme());
        Guid theirs = await AbsentAsync("2026-06-01", "2026-06-07", employeeId: _colleagueId);

        Assert.Null(await Resolve<ISickPayService>(provider)
            .ForAbsenceAsync(theirs, Viewer.Themselves(_employeeId)));

        // And the same read reaches it for somebody who may see the whole company.
        Assert.NotNull(await Resolve<ISickPayService>(provider)
            .ForAbsenceAsync(theirs, Viewer.Everything));
    }

    // ── a pay period ────────────────────────────────────────────────────────

    // The export is a list of people and amounts, so it answers with the caller's own
    // people rather than the company's payroll.
    [SkippableFact]
    public async Task ThePeriodExportCoversOnlyThePeopleTheCallerReaches()
    {
        ServiceProvider provider = await ArrangeAsync();
        await EnrolAsync(provider, Scheme());
        await AbsentAsync("2026-06-01", "2026-06-07");
        await AbsentAsync("2026-06-01", "2026-06-07", employeeId: _colleagueId);

        SickPayPeriodDto everyone = await Resolve<ISickPayService>(provider)
            .ForPeriodAsync(Period(), Viewer.Everything);

        Assert.Equal(2, everyone.PeopleCount);

        SickPayPeriodDto mine = await Resolve<ISickPayService>(provider)
            .ForPeriodAsync(Period(), Viewer.Themselves(_employeeId));

        SickPayPersonDto only = Assert.Single(mine.People);

        Assert.Equal(_employeeId, only.EmployeeId);
        Assert.Equal("Ben Adeyemi", only.EmployeeName);
        Assert.Equal("E-001", only.EmployeeNumber);
    }

    // And the totals are the caller's own totals, not the company's — a narrowed list with
    // a company-wide total at the bottom is worse than no total, because it reads as
    // theirs.
    [SkippableFact]
    public async Task AndTheTotalsAreTheirsRatherThanTheCompanys()
    {
        ServiceProvider provider = await ArrangeAsync();
        await EnrolAsync(provider, Scheme());
        await EnrolAsync(provider, Scheme(name: "Second"), employeeId: _colleagueId);
        await AbsentAsync("2026-06-01", "2026-06-07");
        await AbsentAsync("2026-06-01", "2026-06-07", employeeId: _colleagueId);

        SickPayPeriodDto mine = await Resolve<ISickPayService>(provider)
            .ForPeriodAsync(Period(), Viewer.Themselves(_employeeId));

        Assert.Equal(500m, mine.CompanyTotal);
        Assert.Equal(5m, mine.DaysPaid);
    }

    // A company that does not send a scheme to payroll does not want it in the download.
    // Somebody on no scheme at all stays in: statutory pay is owed whether or not anybody
    // configured a scheme for them.
    [SkippableFact]
    public async Task SchemesTheCompanyDoesNotSendToPayrollAreLeftOut()
    {
        ServiceProvider provider = await ArrangeAsync();
        await EnrolAsync(provider, Scheme(exportToPayroll: false));
        await AbsentAsync("2026-06-01", "2026-06-07");

        // The colleague is on nothing, and still owed statutory pay.
        await AbsentAsync("2026-06-01", "2026-06-07", employeeId: _colleagueId);

        SickPayPeriodDto period = await Resolve<ISickPayService>(provider)
            .ForPeriodAsync(Period(), Viewer.Everything);

        SickPayPersonDto only = Assert.Single(period.People);

        Assert.Equal(_colleagueId, only.EmployeeId);
        Assert.Equal(123.25m, only.StatutoryAmount);
    }

    // Only the days inside the period are counted, so an absence spanning a month end is
    // split between the two payroll runs rather than landing whole in one of them.
    [SkippableFact]
    public async Task OnlyTheDaysInsideThePeriodAreCounted()
    {
        ServiceProvider provider = await ArrangeAsync();
        await EnrolAsync(provider, Scheme());
        await AbsentAsync("2026-06-29", "2026-07-03");

        SickPayPeriodDto july = await Resolve<ISickPayService>(provider)
            .ForPeriodAsync(Period("2026-07-01", "2026-07-31"), Viewer.Everything);

        // Wednesday to Friday: three of the five working days fall in July.
        Assert.Equal(300m, july.CompanyTotal);
        Assert.Equal(3m, july.DaysPaid);

        SickPayPeriodDto june = await Resolve<ISickPayService>(provider)
            .ForPeriodAsync(Period("2026-06-01", "2026-06-30"), Viewer.Everything);

        Assert.Equal(200m, june.CompanyTotal);
    }

    // Named no period, the export answers for the month containing today — which is what
    // somebody about to run payroll means.
    [SkippableFact]
    public async Task NamedNoPeriodItAnswersForTheMonthContainingToday()
    {
        ServiceProvider provider = await ArrangeAsync();
        await EnrolAsync(provider, Scheme());
        await AbsentAsync("2026-12-07", "2026-12-11");
        await AbsentAsync("2026-06-01", "2026-06-07");

        SickPayPeriodDto period = await Resolve<ISickPayService>(provider)
            .ForPeriodAsync(new SickPayPeriodQuery(), Viewer.Everything);

        Assert.Equal(new DateOnly(2026, 12, 1), period.From);
        Assert.Equal(new DateOnly(2026, 12, 31), period.To);

        // June's absence is not December's payroll.
        Assert.Equal(500m, period.CompanyTotal);
    }

    // The day detail is twenty or thirty rows a person, so the export leaves it out unless
    // it is asked for.
    [SkippableFact]
    public async Task TheDayDetailComesOnlyWhenItIsAskedFor()
    {
        ServiceProvider provider = await ArrangeAsync();
        await EnrolAsync(provider, Scheme());
        await AbsentAsync("2026-12-07", "2026-12-11");

        ISickPayService pay = Resolve<ISickPayService>(provider);

        Assert.Empty(Assert.Single(
            (await pay.ForPeriodAsync(new SickPayPeriodQuery(), Viewer.Everything)).People).Days);

        Assert.Equal(5, Assert.Single(
            (await pay.ForPeriodAsync(
                new SickPayPeriodQuery { IncludeDays = true },
                Viewer.Everything)).People).Days.Count);
    }

    // ── statutory rates ─────────────────────────────────────────────────────

    // A UK company starts with the statutory versions, historic ones included: a company
    // importing last year's absences has to be able to price them, and a list that starts
    // at today answers every earlier day with nothing.
    [SkippableFact]
    public async Task AUkCompanyStartsWithTheStatutoryVersions()
    {
        ServiceProvider provider = await ArrangeAsync();

        IReadOnlyList<StatutorySickPayRateDto> rates =
            await Resolve<ISickPayService>(provider).RatesAsync();

        Assert.Equal(3, rates.Count);

        // Newest first, and the current one is the Employment Rights Act arrangement.
        StatutorySickPayRateDto current = rates[0];

        Assert.Equal(new DateOnly(2026, 4, 6), current.EffectiveFrom);
        Assert.Equal(123.25m, current.WeeklyRate);
        Assert.Equal(0, current.WaitingDays);
        Assert.Null(current.LowerEarningsLimit);
        Assert.Equal(80m, current.EarningsPercentCap);
    }

    // Nigeria has no statutory sick pay: its entitlement is stated in the scheme's own
    // step instead, and a table of UK figures sitting behind it would be a payment waiting
    // to be made by mistake.
    [SkippableFact]
    public async Task ANigerianCompanyGetsNoneOfThem()
    {
        ServiceProvider provider = await ArrangeAsync(countryCode: "NG");

        Assert.Empty(await Resolve<ISickPayService>(provider).RatesAsync());
    }

    // April comes round every year and the figure cannot wait for a release.
    [SkippableFact]
    public async Task ARateCanBeRecordedWithoutARelease()
    {
        ServiceProvider provider = await ArrangeAsync();

        StatutorySickPayRateResult saved = await Resolve<ISickPayService>(provider)
            .SaveRateAsync(new StatutorySickPayRateRequest
            {
                EffectiveFrom = new DateOnly(2027, 4, 6),
                WeeklyRate = 128.40m,
                EarningsPercentCap = 80m,
                Note = "2027/28 rates",
            });

        Assert.True(saved.Succeeded, saved.Offending);
        Assert.Equal(128.40m, saved.Rate!.WeeklyRate);

        Assert.Equal(4, (await Resolve<ISickPayService>(provider).RatesAsync()).Count);
    }

    // A rate is identified by the day it starts, so saving 6 April twice is a correction
    // to one figure and not a second figure for the same day — which would make the answer
    // depend on which row the query happened to order first.
    [SkippableFact]
    public async Task SavingTheSameDayTwiceCorrectsItRatherThanDuplicatingIt()
    {
        ServiceProvider provider = await ArrangeAsync();

        await Resolve<ISickPayService>(provider).SaveRateAsync(new StatutorySickPayRateRequest
        {
            EffectiveFrom = new DateOnly(2026, 4, 6),
            WeeklyRate = 999m,
        });

        IReadOnlyList<StatutorySickPayRateDto> rates =
            await Resolve<ISickPayService>(provider).RatesAsync();

        Assert.Equal(3, rates.Count);
        Assert.Equal(999m, rates[0].WeeklyRate);
    }

    // Figures payroll could not use are refused rather than stored. The next thing that
    // reads this table pays somebody from it.
    [SkippableTheory]
    [InlineData(-1, 80, 28, "weeklyRate")]
    [InlineData(120, 0, 28, "earningsPercentCap")]
    [InlineData(120, 101, 28, "earningsPercentCap")]
    [InlineData(120, 80, 0, "maxWeeks")]
    public async Task FiguresPayrollCouldNotUseAreRefused(
        decimal weeklyRate,
        decimal cap,
        int maxWeeks,
        string offending)
    {
        ServiceProvider provider = await ArrangeAsync();

        StatutorySickPayRateResult result = await Resolve<ISickPayService>(provider)
            .SaveRateAsync(new StatutorySickPayRateRequest
            {
                EffectiveFrom = new DateOnly(2027, 4, 6),
                WeeklyRate = weeklyRate,
                EarningsPercentCap = cap,
                MaxWeeks = maxWeeks,
            });

        Assert.False(result.Succeeded);
        Assert.Equal(SickPayRateOutcome.InvalidFigures, result.Outcome);
        Assert.Equal(offending, result.Offending);
    }

    // Deleting a version hands its days back to the one before it, which is the point: a
    // rate recorded by mistake should not leave a gap where nothing answers.
    [SkippableFact]
    public async Task DeletingAVersionHandsItsDaysBackToTheOneBeforeIt()
    {
        ServiceProvider provider = await ArrangeAsync();

        IReadOnlyList<StatutorySickPayRateDto> before =
            await Resolve<ISickPayService>(provider).RatesAsync();

        Assert.True(await Resolve<ISickPayService>(provider).DeleteRateAsync(before[0].Id));

        Guid absence = await AbsentAsync("2026-06-01", "2026-06-07");

        AbsenceSickPayDto? pay = await Resolve<ISickPayService>(provider)
            .ForAbsenceAsync(absence, Viewer.Everything);

        // The 2025 version now answers for June 2026: £118.75 a week, with its three
        // waiting days at the start of the spell.
        Assert.Equal(47.50m, pay!.StatutoryTotal);

        Assert.False(await Resolve<ISickPayService>(provider).DeleteRateAsync(Guid.NewGuid()));
    }

    // The rate in force on the day answers, not the one in force when the question is
    // asked — an absence either side of 6 April is paid at both.
    [SkippableFact]
    public async Task TheRateInForceOnTheDayAnswersForIt()
    {
        ServiceProvider provider = await ArrangeAsync();
        Guid absence = await AbsentAsync("2026-03-30", "2026-04-10");

        AbsenceSickPayDto? pay = await Resolve<ISickPayService>(provider)
            .ForAbsenceAsync(absence, Viewer.Everything);

        Assert.Equal(
            23.75m,
            pay!.Days.Single(day => day.Date == new DateOnly(2026, 4, 3)).StatutoryAmount);

        Assert.Equal(
            24.65m,
            pay.Days.Single(day => day.Date == new DateOnly(2026, 4, 7)).StatutoryAmount);
    }

    private static SickPayPeriodQuery Period(
        string from = "2026-06-01",
        string to = "2026-06-30") => new()
        {
            From = DateOnly.Parse(from),
            To = DateOnly.Parse(to),
        };
}
