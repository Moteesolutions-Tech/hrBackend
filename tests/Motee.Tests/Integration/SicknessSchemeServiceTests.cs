using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Sickness;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Sickness;
using Motee.Infrastructure.Persistence;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;

// Occupational sick pay schemes.
//
// Until this existed, sick pay was the one sickness screen with no endpoint behind it:
// the frontend seeded its schemes in the browser and said so in its own register.
//
// Most of this file is refusals, because every figure in a scheme ends up as somebody's
// sick pay. A pay percentage above 100 overpays quietly; two service bands at the same
// length of service make the entitlement ambiguous with no way to tell which won; bands
// on a rolling scheme are configuration that does nothing, which is worse than
// configuration that is refused.
//
// The entitlement half is about consumption: which step an absence falls in, what a
// waiting day costs, and what happens when the steps run out.
[Collection(PostgresCollection.Name)]
public class SicknessSchemeServiceTests(PostgresFixture fixture)
{
    // Pinned, and in December so a rolling twelve-month window reaches back across a
    // year end — the case where a window measured from a fixed point rather than from
    // the day would quietly disagree.
    private static readonly DateOnly Pinned = new(2026, 12, 1);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Pinned.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _employeeId;
    private Guid _colleagueId;

    private async Task<ServiceProvider> ArrangeAsync(DateOnly? startDate = null)
    {
        await fixture.ResetAsync();

        RegisterTenantResult registration = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Ada",
            LastName = "Okafor",
            Email = "ada@acme.com",
            CompanyName = "Acme Corporation",
            Password = "correct-horse",
            CountryCode = "GB",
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

            seed.Employees.Add(new Employee
            {
                Id = _employeeId,
                TenantId = _tenantId,
                FirstName = "Ben",
                LastName = "Adeyemi",
                Email = "ben@acme.com",
                Status = EmployeeStatus.Active,
                StartDate = startDate ?? new DateOnly(2018, 3, 1),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            seed.Employees.Add(new Employee
            {
                Id = _colleagueId,
                TenantId = _tenantId,
                FirstName = "Chidi",
                LastName = "Nwosu",
                Email = "chidi@acme.com",
                Status = EmployeeStatus.Active,
                StartDate = new DateOnly(2019, 6, 1),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

            // The real UK calendar would otherwise make a spell's cost depend on when
            // the suite runs; the holiday rules get their own tests below.
            seed.PublicHolidays.RemoveRange(seed.PublicHolidays);

            await seed.SaveChangesAsync();
        }

        return provider;
    }

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static SicknessSchemeRequest Enhanced(
        string name = "Enhanced Company Sick Pay",
        SicknessSchemeStatus status = SicknessSchemeStatus.Active,
        EntitlementPeriod period = EntitlementPeriod.Rolling,
        int rollingMonths = 12,
        EntitlementUnit unit = EntitlementUnit.ContractedDays,
        decimal fullPayDays = 22,
        decimal halfPayDays = 22,
        int waitingDays = 0,
        int minServiceDays = 0,
        bool excludeProbation = false,
        decimal fullTimeDaysPerWeek = 5,
        decimal fullTimeWeeklyHours = 40,
        IReadOnlyList<SicknessSchemeStep>? steps = null,
        IReadOnlyList<SicknessServiceBand>? bands = null) => new()
        {
            Name = name,
            Description = "One month at full pay then one month at half.",
            Status = status,
            Period = period,
            RollingMonths = rollingMonths,
            Unit = unit,
            FullTimeDaysPerWeek = fullTimeDaysPerWeek,
            FullTimeWeeklyHours = fullTimeWeeklyHours,
            WaitingDays = waitingDays,
            MinServiceDays = minServiceDays,
            ExcludeProbation = excludeProbation,
            ServiceBands = bands,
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

    private async Task<Guid> EnrolAsync(
        ServiceProvider provider,
        SicknessSchemeRequest request,
        Guid? employeeId = null,
        DateOnly? from = null)
    {
        SicknessSchemeResult created = await Resolve<ISicknessSchemeService>(provider)
            .CreateAsync(request);

        Assert.True(created.Succeeded, $"{created.Outcome} {created.Offending}");

        SicknessSchemeResult assigned = await Resolve<ISicknessSchemeService>(provider)
            .AssignAsync(new AssignSicknessSchemeRequest
            {
                EmployeeId = employeeId ?? _employeeId,
                SchemeId = created.Scheme!.Id,
                EffectiveFrom = from ?? new DateOnly(2026, 1, 1),
            });

        Assert.True(assigned.Succeeded, assigned.Outcome.ToString());

        return created.Scheme.Id;
    }

    private async Task AbsentAsync(
        DateOnly start,
        DateOnly end,
        SicknessApprovalStatus status = SicknessApprovalStatus.Approved,
        Guid? employeeId = null)
    {
        await using MoteeDbContext seed = fixture.CreateContext(_tenantId);

        seed.SicknessRecords.Add(new SicknessRecord
        {
            Id = Guid.NewGuid(),
            TenantId = _tenantId,
            EmployeeId = employeeId ?? _employeeId,
            StartDate = start,
            EndDate = end,
            StartPortion = DayPortion.Full,
            EndPortion = DayPortion.Full,
            ApprovalStatus = status,
            AbsenceState = AbsenceState.Returned,
            NotifiedAt = DateTimeOffset.UtcNow,
            ReportedAt = DateTimeOffset.UtcNow,
        });

        await seed.SaveChangesAsync();
    }

    private Task<EmployeeSicknessSchemeDto?> EntitlementAsync(ServiceProvider provider) =>
        Resolve<ISicknessSchemeService>(provider)
            .ForEmployeeAsync(Viewer.Everything, _employeeId, null);

    // ── creating ────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ASchemeIsStoredWithItsSteps()
    {
        ServiceProvider provider = await ArrangeAsync();

        SicknessSchemeResult result = await Resolve<ISicknessSchemeService>(provider)
            .CreateAsync(Enhanced());

        Assert.True(result.Succeeded, result.Outcome.ToString());

        SicknessSchemeDto scheme = result.Scheme!;

        Assert.Equal("Enhanced Company Sick Pay", scheme.Name);
        Assert.Equal(2, scheme.Steps.Count);
        Assert.Equal(100m, scheme.Steps[0].PayPercent);
        Assert.Equal(50m, scheme.Steps[1].PayPercent);
    }

    // The steps survive the round trip through jsonb. Worth its own test because the
    // column is serialised behind a value converter: a missing comparer would make the
    // save a no-op and the list would read back empty with no error anywhere.
    [SkippableFact]
    public async Task StepsSurviveReadingTheSchemeBack()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Resolve<ISicknessSchemeService>(provider).CreateAsync(Enhanced()))
            .Scheme!.Id;

        SicknessSchemeDto? read = await Resolve<ISicknessSchemeService>(provider).GetAsync(id);

        Assert.NotNull(read);
        Assert.Equal(2, read.Steps.Count);
        Assert.Equal(22m, read.Steps[0].Amount);
        Assert.Equal(EntitlementPeriod.Rolling, read.Period);
        Assert.Equal(EntitlementUnit.ContractedDays, read.Unit);
    }

    // A scheme with no steps at all is a real configuration, not an unfinished one:
    // "statutory only" means exactly that, and refusing it would make the commonest UK
    // arrangement unexpressible.
    [SkippableFact]
    public async Task ASchemeWithNoStepsIsAllowedWhereStatutoryPayApplies()
    {
        ServiceProvider provider = await ArrangeAsync();

        SicknessSchemeResult result = await Resolve<ISicknessSchemeService>(provider)
            .CreateAsync(Enhanced(name: "Statutory Sick Pay only", steps: []));

        Assert.True(result.Succeeded, result.Outcome.ToString());
        Assert.Empty(result.Scheme!.Steps);
        Assert.True(result.Scheme.ApplyStatutory);
    }

    // But a scheme with no steps *and* no statutory pay grants nothing to anybody.
    // Allowed as a draft, because somebody building one has to be able to save half of
    // it; refused on the way to Active.
    [SkippableFact]
    public async Task ASchemeGrantingNothingCanBeDraftedButNotActivated()
    {
        ServiceProvider provider = await ArrangeAsync();

        ISicknessSchemeService schemes = Resolve<ISicknessSchemeService>(provider);

        SicknessSchemeResult draft = await schemes.CreateAsync(
            Enhanced(name: "Half-built", status: SicknessSchemeStatus.Draft, steps: [])
                with { ApplyStatutory = false });

        Assert.True(draft.Succeeded, draft.Outcome.ToString());

        SicknessSchemeResult activated = await Resolve<ISicknessSchemeService>(provider)
            .UpdateAsync(
                draft.Scheme!.Id,
                Enhanced(name: "Half-built", steps: []) with { ApplyStatutory = false });

        Assert.Equal(SicknessSchemeOutcome.GrantsNothing, activated.Outcome);
    }

    // ── refusals ────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task TwoSchemesCannotShareAName()
    {
        ServiceProvider provider = await ArrangeAsync();

        Assert.True((await Resolve<ISicknessSchemeService>(provider).CreateAsync(Enhanced()))
            .Succeeded);

        SicknessSchemeResult second = await Resolve<ISicknessSchemeService>(provider)
            .CreateAsync(Enhanced(name: "enhanced company sick pay"));

        Assert.Equal(SicknessSchemeOutcome.DuplicateName, second.Outcome);
    }

    // Above 100% overpays quietly, and the figure still looks plausible on a payslip.
    [SkippableTheory]
    [InlineData(101)]
    [InlineData(-1)]
    public async Task APayPercentageOutsideNoughtToAHundredIsRefused(decimal percent)
    {
        ServiceProvider provider = await ArrangeAsync();

        SicknessSchemeResult result = await Resolve<ISicknessSchemeService>(provider)
            .CreateAsync(Enhanced(steps:
            [
                new SicknessSchemeStep
                {
                    Label = "Sick at odd pay", Amount = 10, PayPercent = percent,
                },
            ]));

        Assert.Equal(SicknessSchemeOutcome.InvalidStep, result.Outcome);
        Assert.Equal("Sick at odd pay", result.Offending);
    }

    // A step without a label is a row on the screen with no name, and the label is what
    // tells somebody which stage they have reached.
    [SkippableFact]
    public async Task AStepWithoutALabelIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        SicknessSchemeResult result = await Resolve<ISicknessSchemeService>(provider)
            .CreateAsync(Enhanced(steps:
            [
                new SicknessSchemeStep { Label = "  ", Amount = 10, PayPercent = 100 },
            ]));

        Assert.Equal(SicknessSchemeOutcome.InvalidStep, result.Outcome);
    }

    [SkippableFact]
    public async Task ANegativeStepAmountIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        SicknessSchemeResult result = await Resolve<ISicknessSchemeService>(provider)
            .CreateAsync(Enhanced(fullPayDays: -5));

        Assert.Equal(SicknessSchemeOutcome.InvalidStep, result.Outcome);
    }

    // Bands and the period have to agree about where the entitlement comes from. Bands
    // on a rolling scheme are configuration that silently does nothing.
    [SkippableFact]
    public async Task ServiceBandsOnARollingSchemeAreRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        SicknessSchemeResult result = await Resolve<ISicknessSchemeService>(provider)
            .CreateAsync(Enhanced(bands:
            [
                new SicknessServiceBand
                {
                    MinServiceMonths = 12,
                    Steps =
                    [
                        new SicknessSchemeStep
                        {
                            Label = "Sick at full pay", Amount = 20, PayPercent = 100,
                        },
                    ],
                },
            ]));

        Assert.Equal(SicknessSchemeOutcome.ServiceBandsMismatch, result.Outcome);
        Assert.Equal("period", result.Offending);
    }

    // And the other way: a length-of-service scheme with no bands falls back to the
    // plain steps and quietly ignores the choice somebody made.
    [SkippableFact]
    public async Task ALengthOfServiceSchemeWithNoBandsIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        SicknessSchemeResult result = await Resolve<ISicknessSchemeService>(provider)
            .CreateAsync(Enhanced(period: EntitlementPeriod.LengthOfService));

        Assert.Equal(SicknessSchemeOutcome.ServiceBandsMismatch, result.Outcome);
        Assert.Equal("serviceBands", result.Offending);
    }

    // Two bands at the same length of service make the entitlement ambiguous with no
    // way to say which one won.
    [SkippableFact]
    public async Task TwoServiceBandsAtTheSameLengthAreRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        SicknessSchemeStep step = new()
        {
            Label = "Sick at full pay", Amount = 20, PayPercent = 100,
        };

        SicknessSchemeResult result = await Resolve<ISicknessSchemeService>(provider)
            .CreateAsync(Enhanced(
                period: EntitlementPeriod.LengthOfService,
                bands:
                [
                    new SicknessServiceBand { MinServiceMonths = 12, Steps = [step] },
                    new SicknessServiceBand { MinServiceMonths = 12, Steps = [step] },
                ]));

        Assert.Equal(SicknessSchemeOutcome.DuplicateServiceBand, result.Outcome);
        Assert.Equal("12", result.Offending);
    }

    [SkippableTheory]
    [InlineData(0)]
    [InlineData(-6)]
    public async Task ARollingPeriodOfNoMonthsIsRefused(int months)
    {
        ServiceProvider provider = await ArrangeAsync();

        SicknessSchemeResult result = await Resolve<ISicknessSchemeService>(provider)
            .CreateAsync(Enhanced(rollingMonths: months));

        Assert.Equal(SicknessSchemeOutcome.InvalidRollingMonths, result.Outcome);
    }

    [SkippableTheory]
    [InlineData(0, 40)]
    [InlineData(8, 40)]
    [InlineData(5, 0)]
    [InlineData(5, 200)]
    public async Task AnImpossibleFullTimeWeekIsRefused(decimal days, decimal hours)
    {
        ServiceProvider provider = await ArrangeAsync();

        SicknessSchemeResult result = await Resolve<ISicknessSchemeService>(provider)
            .CreateAsync(Enhanced(fullTimeDaysPerWeek: days, fullTimeWeeklyHours: hours));

        Assert.Equal(SicknessSchemeOutcome.InvalidFullTimeBasis, result.Outcome);
    }

    [SkippableFact]
    public async Task ANegativeWaitingPeriodIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        SicknessSchemeResult result = await Resolve<ISicknessSchemeService>(provider)
            .CreateAsync(Enhanced(waitingDays: -1));

        Assert.Equal(SicknessSchemeOutcome.InvalidSpellRule, result.Outcome);
    }

    [SkippableFact]
    public async Task ASchemeWithNoNameIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        SicknessSchemeResult result = await Resolve<ISicknessSchemeService>(provider)
            .CreateAsync(Enhanced(name: "   "));

        Assert.Equal(SicknessSchemeOutcome.NameRequired, result.Outcome);
    }

    // ── entitlement ─────────────────────────────────────────────────────────

    // Nobody enrolled means no company scheme answers: statutory pay alone, said
    // plainly rather than as a zero with no explanation.
    [SkippableFact]
    public async Task AnEmployeeOnNoSchemeIsNotEntitledAndSaysWhy()
    {
        ServiceProvider provider = await ArrangeAsync();

        EmployeeSicknessSchemeDto? held = await EntitlementAsync(provider);

        Assert.NotNull(held);
        Assert.Null(held.Scheme);
        Assert.False(held.Eligible);
        Assert.NotNull(held.Reason);
        Assert.Empty(held.Lines);
    }

    // Nothing taken: the full entitlement, in both the scheme's unit and the employee's
    // days.
    [SkippableFact]
    public async Task AnEnrolledEmployeeWithNoAbsenceHasTheWholeEntitlement()
    {
        ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Enhanced());

        EmployeeSicknessSchemeDto? held = await EntitlementAsync(provider);

        Assert.NotNull(held);
        Assert.True(held.Eligible);
        Assert.Equal(2, held.Lines.Count);
        Assert.Equal(22m, held.Lines[0].EntitledDays);
        Assert.Equal(0m, held.Used);
        Assert.Equal(44m, held.Remaining);
    }

    // A working week off spends five days of the first step, and the weekend is not
    // charged.
    [SkippableFact]
    public async Task AWeekOffSpendsTheWorkingDaysOfTheFirstStep()
    {
        ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Enhanced());

        // Monday 2 November 2026 to Sunday 8 November: five working days.
        await AbsentAsync(new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 8));

        EmployeeSicknessSchemeDto? held = await EntitlementAsync(provider);

        Assert.Equal(5m, held!.Used);
        Assert.Equal(5m, held.Lines[0].Used);
        Assert.Equal(17m, held.Lines[0].Remaining);
        Assert.Equal(0m, held.Lines[1].Used);
        Assert.Equal(39m, held.Remaining);
    }

    // Past the first step the rest falls to half pay. The twenty-third day is a half-pay
    // day, not a second helping of the first step.
    [SkippableFact]
    public async Task AlongAbsenceSpillsIntoTheHalfPayStep()
    {
        ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Enhanced());

        // Six working weeks to 1 December: thirty working days against a 22-day step.
        await AbsentAsync(new DateOnly(2026, 10, 19), new DateOnly(2026, 11, 27));

        EmployeeSicknessSchemeDto? held = await EntitlementAsync(provider);

        Assert.Equal(30m, held!.Used);
        Assert.Equal(22m, held.Lines[0].Used);
        Assert.Equal(0m, held.Lines[0].Remaining);
        Assert.Equal(8m, held.Lines[1].Used);
    }

    // A rejected absence is not an absence, so it spends nothing.
    [SkippableFact]
    public async Task ARejectedAbsenceSpendsNothing()
    {
        ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Enhanced());

        await AbsentAsync(
            new DateOnly(2026, 11, 2),
            new DateOnly(2026, 11, 6),
            SicknessApprovalStatus.Rejected);

        Assert.Equal(0m, (await EntitlementAsync(provider))!.Used);
    }

    // A waiting day is unpaid by design, so charging it would take entitlement the
    // scheme deliberately withheld.
    [SkippableFact]
    public async Task WaitingDaysSpendNothing()
    {
        ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Enhanced(waitingDays: 3));

        await AbsentAsync(new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 6));

        Assert.Equal(2m, (await EntitlementAsync(provider))!.Used);
    }

    // The rolling window looks back from the day, so an absence older than it does not
    // count — which is the whole thing a rolling scheme exists to do.
    [SkippableFact]
    public async Task AnAbsenceOlderThanTheRollingWindowDoesNotCount()
    {
        ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Enhanced(), from: new DateOnly(2024, 1, 1));

        // Well over twelve months before the pinned day.
        await AbsentAsync(new DateOnly(2025, 6, 2), new DateOnly(2025, 6, 6));

        Assert.Equal(0m, (await EntitlementAsync(provider))!.Used);
    }

    // And a shorter window moves the cut-off, so the setting has to change the figure.
    [SkippableFact]
    public async Task AShorterRollingWindowForgetsSooner()
    {
        ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Enhanced(rollingMonths: 3), from: new DateOnly(2026, 1, 1));

        // Six months before the pinned December day: inside twelve months, outside three.
        await AbsentAsync(new DateOnly(2026, 6, 1), new DateOnly(2026, 6, 5));

        EmployeeSicknessSchemeDto? held = await EntitlementAsync(provider);

        Assert.Equal(0m, held!.Used);
        Assert.Equal(new DateOnly(2026, 9, 1), held.PeriodStart);
    }

    // A waiting period not yet served means no entitlement, with the reason said rather
    // than a bare zero.
    [SkippableFact]
    public async Task AWaitingPeriodNotYetServedLeavesNothingEntitled()
    {
        ServiceProvider provider = await ArrangeAsync(startDate: new DateOnly(2026, 11, 20));

        await EnrolAsync(
            provider, Enhanced(minServiceDays: 90), from: new DateOnly(2026, 11, 20));

        EmployeeSicknessSchemeDto? held = await EntitlementAsync(provider);

        Assert.False(held!.Eligible);
        Assert.NotNull(held.Reason);
        Assert.Equal(0m, held.Remaining);

        // The steps are still shown, so somebody can see what they will get once the
        // waiting period is behind them.
        Assert.Equal(2, held.Lines.Count);
    }

    // Length-of-service bands pick the highest reached, and the window renews on the
    // anniversary of joining.
    [SkippableFact]
    public async Task AServiceSchemeUsesTheBandTheirServiceHasReached()
    {
        ServiceProvider provider = await ArrangeAsync(startDate: new DateOnly(2018, 3, 1));

        SicknessSchemeStep Step(string label, decimal amount, decimal percent) =>
            new() { Label = label, Amount = amount, PayPercent = percent };

        await EnrolAsync(provider, Enhanced(
            name: "Service-based Company Sick Pay",
            period: EntitlementPeriod.LengthOfService,
            unit: EntitlementUnit.Weeks,
            steps: [Step("Sick at full pay", 1, 100)],
            bands:
            [
                new SicknessServiceBand
                {
                    MinServiceMonths = 0, Steps = [Step("Sick at full pay", 1, 100)],
                },
                new SicknessServiceBand
                {
                    MinServiceMonths = 60,
                    Steps =
                    [
                        Step("Sick at full pay", 26, 100),
                        Step("Sick at half pay", 26, 50),
                    ],
                },
            ]));

        EmployeeSicknessSchemeDto? held = await EntitlementAsync(provider);

        Assert.True(held!.Eligible);
        Assert.Equal(2, held.Lines.Count);

        // 26 weeks, and 26 of their five-day weeks is 130 days.
        Assert.Equal(26m, held.Lines[0].Entitled);
        Assert.Equal(130m, held.Lines[0].EntitledDays);

        // The window renews on the anniversary of joining: 1 March 2026.
        Assert.Equal(new DateOnly(2026, 3, 1), held.PeriodStart);
    }

    // ── enrolment ───────────────────────────────────────────────────────────

    // Moving somebody closes the enrolment they were on the day before the new one
    // starts. Left open, two schemes would cover the same day and the entitlement would
    // depend on which row the query happened to return first.
    [SkippableFact]
    public async Task MovingSomebodyClosesTheEnrolmentTheyWereOn()
    {
        ServiceProvider provider = await ArrangeAsync();

        ISicknessSchemeService schemes = Resolve<ISicknessSchemeService>(provider);

        Guid first = (await schemes.CreateAsync(Enhanced())).Scheme!.Id;
        Guid second = (await schemes.CreateAsync(
            Enhanced(name: "Senior Sick Pay", fullPayDays: 60))).Scheme!.Id;

        await schemes.AssignAsync(new AssignSicknessSchemeRequest
        {
            EmployeeId = _employeeId,
            SchemeId = first,
            EffectiveFrom = new DateOnly(2026, 1, 1),
        });

        await schemes.AssignAsync(new AssignSicknessSchemeRequest
        {
            EmployeeId = _employeeId,
            SchemeId = second,
            EffectiveFrom = new DateOnly(2026, 7, 1),
        });

        ISicknessSchemeService read = Resolve<ISicknessSchemeService>(provider);

        EmployeeSicknessSchemeDto? before = await read.ForEmployeeAsync(
            Viewer.Everything, _employeeId, new DateOnly(2026, 6, 30));

        EmployeeSicknessSchemeDto? after = await read.ForEmployeeAsync(
            Viewer.Everything, _employeeId, new DateOnly(2026, 7, 1));

        Assert.Equal(first, before!.Scheme!.Id);
        Assert.Equal(new DateOnly(2026, 6, 30), before.EffectiveTo);
        Assert.Equal(second, after!.Scheme!.Id);
        Assert.Null(after.EffectiveTo);
    }

    // The correction everybody makes within a minute of the mistake: put somebody on one
    // scheme, notice it was the wrong one, put them on the right one the same day.
    //
    // This returned a 500 from develop. The enrolment being replaced was closed the day
    // before the new one starts — which, for one that started the same day, is the day
    // before it began, and the database checks that an end date is not before its start.
    [SkippableFact]
    public async Task MovingSomebodyTheSameDayTheyWereEnrolledIsACorrectionNotACrash()
    {
        ServiceProvider provider = await ArrangeAsync();

        ISicknessSchemeService schemes = Resolve<ISicknessSchemeService>(provider);

        Guid wrong = (await schemes.CreateAsync(Enhanced())).Scheme!.Id;
        Guid right = (await schemes.CreateAsync(
            Enhanced(name: "Senior Sick Pay", fullPayDays: 60))).Scheme!.Id;

        DateOnly day = new(2026, 3, 2);

        Assert.True((await schemes.AssignAsync(new AssignSicknessSchemeRequest
        {
            EmployeeId = _employeeId,
            SchemeId = wrong,
            EffectiveFrom = day,
        })).Succeeded);

        Assert.True((await schemes.AssignAsync(new AssignSicknessSchemeRequest
        {
            EmployeeId = _employeeId,
            SchemeId = right,
            EffectiveFrom = day,
        })).Succeeded);

        EmployeeSicknessSchemeDto? held = await Resolve<ISicknessSchemeService>(provider)
            .ForEmployeeAsync(Viewer.Everything, _employeeId, day);

        // The right one, open-ended, and no trace of a day spent on the wrong one —
        // because they never spent one on it.
        Assert.Equal(right, held!.Scheme!.Id);
        Assert.Equal(day, held.EffectiveFrom);
        Assert.Null(held.EffectiveTo);

        await using MoteeDbContext check = fixture.CreateContext(_tenantId);

        Assert.Equal(
            1,
            await check.SicknessSchemeEnrolments.CountAsync(
                enrolment => enrolment.EmployeeId == _employeeId));
    }

    // The other way the same check fails: a change is dated ahead, and a second
    // assignment is backdated behind it. Closing the future one "the day before" would
    // end it before it begins.
    [SkippableFact]
    public async Task BackdatingBehindAChangeAlreadyDatedAheadLeavesBothStanding()
    {
        ServiceProvider provider = await ArrangeAsync();

        ISicknessSchemeService schemes = Resolve<ISicknessSchemeService>(provider);

        Guid later = (await schemes.CreateAsync(Enhanced())).Scheme!.Id;
        Guid earlier = (await schemes.CreateAsync(
            Enhanced(name: "Senior Sick Pay", fullPayDays: 60))).Scheme!.Id;

        // Agreed in advance: they move to the new scheme in July.
        Assert.True((await schemes.AssignAsync(new AssignSicknessSchemeRequest
        {
            EmployeeId = _employeeId,
            SchemeId = later,
            EffectiveFrom = new DateOnly(2026, 7, 1),
        })).Succeeded);

        // And then somebody records what they were on before that, from January.
        Assert.True((await schemes.AssignAsync(new AssignSicknessSchemeRequest
        {
            EmployeeId = _employeeId,
            SchemeId = earlier,
            EffectiveFrom = new DateOnly(2026, 1, 1),
        })).Succeeded);

        ISicknessSchemeService read = Resolve<ISicknessSchemeService>(provider);

        EmployeeSicknessSchemeDto? spring = await read.ForEmployeeAsync(
            Viewer.Everything, _employeeId, new DateOnly(2026, 4, 1));

        EmployeeSicknessSchemeDto? autumn = await read.ForEmployeeAsync(
            Viewer.Everything, _employeeId, new DateOnly(2026, 9, 1));

        // The backdated one runs up to the day before the change already on the books,
        // rather than through it: the July decision is somebody's, not ours to discard.
        Assert.Equal(earlier, spring!.Scheme!.Id);
        Assert.Equal(new DateOnly(2026, 6, 30), spring.EffectiveTo);

        Assert.Equal(later, autumn!.Scheme!.Id);
        Assert.Null(autumn.EffectiveTo);
    }

    // Unchanged behaviour, asserted because the fix above rewrote the loop around it.
    [SkippableFact]
    public async Task AssigningTheSameSchemeFromTheSameDayChangesNothing()
    {
        ServiceProvider provider = await ArrangeAsync();

        ISicknessSchemeService schemes = Resolve<ISicknessSchemeService>(provider);

        Guid id = (await schemes.CreateAsync(Enhanced())).Scheme!.Id;

        DateOnly day = new(2026, 3, 2);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            Assert.True((await schemes.AssignAsync(new AssignSicknessSchemeRequest
            {
                EmployeeId = _employeeId,
                SchemeId = id,
                EffectiveFrom = day,
            })).Succeeded);
        }

        await using MoteeDbContext check = fixture.CreateContext(_tenantId);

        // One enrolment, still open. Closing and reopening it would leave a one-day gap
        // in their own history.
        SicknessSchemeEnrolment only = await check.SicknessSchemeEnrolments.SingleAsync(
            enrolment => enrolment.EmployeeId == _employeeId);

        Assert.Equal(day, only.EffectiveFrom);
        Assert.Null(only.EffectiveTo);
    }

    [SkippableFact]
    public async Task EnrollingSomebodyWhoDoesNotExistIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = (await Resolve<ISicknessSchemeService>(provider).CreateAsync(Enhanced()))
            .Scheme!.Id;

        SicknessSchemeResult result = await Resolve<ISicknessSchemeService>(provider)
            .AssignAsync(new AssignSicknessSchemeRequest
            {
                EmployeeId = Guid.NewGuid(),
                SchemeId = id,
            });

        Assert.Equal(SicknessSchemeOutcome.EmployeeNotFound, result.Outcome);
    }

    [SkippableFact]
    public async Task EnrollingSomebodyOnAnArchivedSchemeIsRefused()
    {
        ServiceProvider provider = await ArrangeAsync();

        ISicknessSchemeService schemes = Resolve<ISicknessSchemeService>(provider);

        Guid id = (await schemes.CreateAsync(Enhanced())).Scheme!.Id;

        Assert.True((await schemes.ArchiveAsync(id)).Succeeded);

        SicknessSchemeResult result = await Resolve<ISicknessSchemeService>(provider)
            .AssignAsync(new AssignSicknessSchemeRequest
            {
                EmployeeId = _employeeId,
                SchemeId = id,
            });

        Assert.Equal(SicknessSchemeOutcome.Archived, result.Outcome);
    }

    // ── archiving ───────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ASchemeWithPeopleOnItCannotBeArchived()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = await EnrolAsync(provider, Enhanced());

        SicknessSchemeResult result = await Resolve<ISicknessSchemeService>(provider)
            .ArchiveAsync(id);

        Assert.Equal(SicknessSchemeOutcome.StillEnrolled, result.Outcome);
    }

    // ── reach ───────────────────────────────────────────────────────────────

    // Somebody's sick pay entitlement is as much a fact about them as their medical
    // note. SelfServicePolicy hands every signed-in employee View at Self scope on the
    // modules behind this, which passes the permission check and narrows nothing — so
    // the narrowing has to happen in the service.
    [SkippableFact]
    public async Task AnEmployeeCannotReadAColleaguesEntitlement()
    {
        ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Enhanced(), employeeId: _colleagueId);

        EmployeeSicknessSchemeDto? held = await Resolve<ISicknessSchemeService>(provider)
            .ForEmployeeAsync(Viewer.Themselves(_employeeId), _colleagueId);

        Assert.Null(held);
    }

    [SkippableFact]
    public async Task AnEmployeeCanReadTheirOwnEntitlement()
    {
        ServiceProvider provider = await ArrangeAsync();

        await EnrolAsync(provider, Enhanced());

        EmployeeSicknessSchemeDto? held = await Resolve<ISicknessSchemeService>(provider)
            .ForEmployeeAsync(Viewer.Themselves(_employeeId), _employeeId);

        Assert.NotNull(held);
        Assert.True(held.Eligible);
    }

    // ── the list ────────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task TheListSaysHowManyPeopleAreOnEachScheme()
    {
        ServiceProvider provider = await ArrangeAsync();

        Guid id = await EnrolAsync(provider, Enhanced());

        await Resolve<ISicknessSchemeService>(provider).AssignAsync(
            new AssignSicknessSchemeRequest { EmployeeId = _colleagueId, SchemeId = id });

        IReadOnlyList<SicknessSchemeDto> listed =
            await Resolve<ISicknessSchemeService>(provider).ListAsync();

        Assert.Equal(2, listed.Single(scheme => scheme.Id == id).EnrolledCount);
    }
}
