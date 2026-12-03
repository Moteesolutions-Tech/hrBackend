using Motee.Domain.Sickness;

namespace Motee.Tests.Unit;

// Occupational sick pay entitlement: which step a day of sickness falls in, over which
// window, and for whom.
//
// The schemes here are the frontend's own seeds (src/lib/sickness/seeds.ts) and the
// rules are ported from its engine (src/lib/sickness/sick-pay.ts), so the two cannot
// drift. Sick pay is the figure somebody disputes, and a backend that disagrees with
// the screen by half a day leaves nobody able to say which is right.
//
// Every case below is a place where the obvious reading is wrong in a way that still
// produces a plausible number:
//
//   · Steps consume in order and by total, so day 23 of a "22 full then 22 half"
//     scheme is a half-pay day, not a second full-pay allowance.
//   · Service bands are the highest reached, not the sum of those passed.
//   · A rolling window looks back from the day, so nobody resets their entitlement by
//     waiting for January.
//   · A 0% step still consumes entitlement — "SSP only" is a stage, not an absence of
//     one.
//
// Written before the service.
public class SicknessSchemeTests
{
    private static SicknessScheme Enhanced() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Enhanced Company Sick Pay",
        Period = EntitlementPeriod.Rolling,
        RollingMonths = 12,
        Unit = EntitlementUnit.ContractedDays,
        FullTimeDaysPerWeek = 5,
        FullTimeWeeklyHours = 40,
        PartTimeFormula = SicknessPartTimeFormula.DaysRatio,
        MinServiceDays = 90,
        ExcludeProbation = true,
        LinkingDays = 56,
        Steps =
        [
            new SicknessSchemeStep { Label = "Sick at full pay", Amount = 22, PayPercent = 100 },
            new SicknessSchemeStep { Label = "Sick at half pay", Amount = 22, PayPercent = 50 },
        ],
    };

    // The frontend's "Service-based Company Sick Pay": bands renewed each service year.
    private static SicknessScheme ServiceBased() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Service-based Company Sick Pay",
        Period = EntitlementPeriod.LengthOfService,
        Unit = EntitlementUnit.Weeks,
        FullTimeDaysPerWeek = 5,
        FullTimeWeeklyHours = 40,
        ExcludeProbation = true,
        Steps = [new SicknessSchemeStep { Label = "Sick at full pay", Amount = 1, PayPercent = 100 }],
        ServiceBands =
        [
            new SicknessServiceBand
            {
                MinServiceMonths = 0,
                Steps =
                [
                    new SicknessSchemeStep
                    {
                        Label = "Sick at full pay", Amount = 1, PayPercent = 100,
                    },
                ],
            },
            new SicknessServiceBand
            {
                MinServiceMonths = 12,
                Steps =
                [
                    new SicknessSchemeStep
                    {
                        Label = "Sick at full pay", Amount = 4, PayPercent = 100,
                    },
                    new SicknessSchemeStep
                    {
                        Label = "Sick at half pay", Amount = 4, PayPercent = 50,
                    },
                ],
            },
            new SicknessServiceBand
            {
                MinServiceMonths = 60,
                Steps =
                [
                    new SicknessSchemeStep
                    {
                        Label = "Sick at full pay", Amount = 26, PayPercent = 100,
                    },
                    new SicknessSchemeStep
                    {
                        Label = "Sick at half pay", Amount = 26, PayPercent = 50,
                    },
                ],
            },
        ],
    };

    // The frontend's "Statutory Sick Pay only": no company steps at all.
    private static SicknessScheme StatutoryOnly() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Statutory Sick Pay only",
        Period = EntitlementPeriod.Rolling,
        RollingMonths = 12,
        Steps = [],
        ApplyStatutory = true,
    };

    private static SicknessSchemeEmployee Employee(
        string startDate = "2018-03-01",
        decimal daysPerWeek = 5,
        decimal weeklyHours = 40,
        bool onProbation = false,
        Guid? employmentTypeId = null) => new()
        {
            StartDate = DateOnly.Parse(startDate),
            DaysPerWeek = daysPerWeek,
            WeeklyHours = weeklyHours,
            OnProbation = onProbation,
            EmploymentTypeId = employmentTypeId,
        };

    private static DateOnly On(string date) => DateOnly.Parse(date);

    // ── steps consume in order ──────────────────────────────────────────────

    // Nothing used yet: the first step.
    [Fact]
    public void TheFirstDayOfSicknessFallsInTheFirstStep()
    {
        SicknessScheme scheme = Enhanced();
        SicknessSchemeEmployee employee = Employee();

        SicknessSchemeStep? step = SicknessSchemes.StepAfter(
            scheme, SicknessSchemes.StepsFor(scheme, employee, On("2026-06-01")), employee, used: 0);

        Assert.Equal("Sick at full pay", step!.Label);
        Assert.Equal(100m, step.PayPercent);
    }

    // Twenty-two days in, full pay is spent. The twenty-third day is half pay, not a
    // second helping of the first step — read per-step rather than cumulatively, the
    // scheme would silently pay double what it says.
    [Fact]
    public void TheDayAfterTheFirstStepIsExhaustedFallsIntoTheSecond()
    {
        SicknessScheme scheme = Enhanced();
        SicknessSchemeEmployee employee = Employee();
        IReadOnlyList<SicknessSchemeStep> steps =
            SicknessSchemes.StepsFor(scheme, employee, On("2026-06-01"));

        Assert.Equal(
            "Sick at full pay",
            SicknessSchemes.StepAfter(scheme, steps, employee, used: 21.5m)!.Label);

        Assert.Equal(
            "Sick at half pay",
            SicknessSchemes.StepAfter(scheme, steps, employee, used: 22m)!.Label);
    }

    // Past every step there is nothing left: unpaid, SSP aside. Null rather than a
    // zero-percent step, because "exhausted" and "a step that pays nothing" are
    // different things to say on a screen.
    [Fact]
    public void OnceEveryStepIsSpentThereIsNoStepLeft()
    {
        SicknessScheme scheme = Enhanced();
        SicknessSchemeEmployee employee = Employee();

        Assert.Null(SicknessSchemes.StepAfter(
            scheme,
            SicknessSchemes.StepsFor(scheme, employee, On("2026-06-01")),
            employee,
            used: 44m));
    }

    // A step paying nothing still consumes entitlement. An "SSP only" stage is a stage
    // somebody has reached, and skipping it would move them straight to unpaid.
    [Fact]
    public void AStepPayingNothingStillConsumesEntitlement()
    {
        SicknessScheme scheme = Enhanced();
        scheme.Steps =
        [
            new SicknessSchemeStep { Label = "Sick at full pay", Amount = 5, PayPercent = 100 },
            new SicknessSchemeStep { Label = "Statutory only", Amount = 10, PayPercent = 0 },
        ];

        SicknessSchemeEmployee employee = Employee();

        SicknessSchemeStep? step = SicknessSchemes.StepAfter(
            scheme,
            SicknessSchemes.StepsFor(scheme, employee, On("2026-06-01")),
            employee,
            used: 7m);

        Assert.Equal("Statutory only", step!.Label);
        Assert.Equal(0m, step.PayPercent);
    }

    // A scheme with no steps pays nothing from day one, which is exactly what "SSP
    // only" means.
    [Fact]
    public void ASchemeWithNoStepsNeverPaysCompanySickPay()
    {
        SicknessScheme scheme = StatutoryOnly();
        SicknessSchemeEmployee employee = Employee();

        Assert.Null(SicknessSchemes.StepAfter(
            scheme,
            SicknessSchemes.StepsFor(scheme, employee, On("2026-06-01")),
            employee,
            used: 0));
    }

    // ── service bands ───────────────────────────────────────────────────────

    // Three years' service against bands at 0, 12 and 60 months: the twelve-month band,
    // which is the highest reached — not the sixty-month one, and not the sum.
    [Fact]
    public void TheServiceBandIsTheHighestReachedAndNotTheSum()
    {
        SicknessScheme scheme = ServiceBased();

        IReadOnlyList<SicknessSchemeStep> steps = SicknessSchemes.StepsFor(
            scheme, Employee("2023-06-01"), On("2026-06-01"));

        Assert.Equal(2, steps.Count);
        Assert.Equal(4m, steps[0].Amount);
        Assert.Equal(4m, steps[1].Amount);
    }

    // Eight years in, the top band.
    [Fact]
    public void LongServiceReachesTheTopBand()
    {
        SicknessScheme scheme = ServiceBased();

        IReadOnlyList<SicknessSchemeStep> steps = SicknessSchemes.StepsFor(
            scheme, Employee("2018-03-01"), On("2026-06-01"));

        Assert.Equal(26m, steps[0].Amount);
    }

    // A fortnight in, the starting band — one week, not the four a twelve-month
    // employee gets.
    [Fact]
    public void ANewStarterGetsTheStartingBand()
    {
        SicknessScheme scheme = ServiceBased();

        IReadOnlyList<SicknessSchemeStep> steps = SicknessSchemes.StepsFor(
            scheme, Employee("2026-05-18"), On("2026-06-01"));

        Assert.Equal(1m, Assert.Single(steps).Amount);
    }

    // Eleven months and twenty-nine days is not a year. Counted by whole months, so
    // the band turns over on the date and not a day early.
    [Fact]
    public void AlmostAYearIsNotAYear()
    {
        SicknessScheme scheme = ServiceBased();

        Assert.Equal(
            1m,
            SicknessSchemes.StepsFor(scheme, Employee("2025-06-02"), On("2026-06-01"))[0].Amount);

        Assert.Equal(
            4m,
            SicknessSchemes.StepsFor(scheme, Employee("2025-06-01"), On("2026-06-01"))[0].Amount);
    }

    // Bands apply only where the scheme says they do. A rolling scheme that happens to
    // carry bands uses its own steps — otherwise configuring one would silently change
    // the other.
    [Fact]
    public void BandsAreIgnoredUnlessThePeriodIsLengthOfService()
    {
        SicknessScheme scheme = ServiceBased();
        scheme.Period = EntitlementPeriod.Rolling;

        IReadOnlyList<SicknessSchemeStep> steps = SicknessSchemes.StepsFor(
            scheme, Employee("2018-03-01"), On("2026-06-01"));

        Assert.Equal(1m, Assert.Single(steps).Amount);
    }

    // ── part-time ───────────────────────────────────────────────────────────

    // Three days a week on a five-day scheme: 22 × 3/5 = 13.2, rounded to the nearest
    // half day.
    [Fact]
    public void PartTimeStepsAreProRatedByDaysWorked()
    {
        SicknessScheme scheme = Enhanced();

        IReadOnlyList<SicknessSchemeStep> steps = SicknessSchemes.StepsFor(
            scheme, Employee(daysPerWeek: 3), On("2026-06-01"));

        Assert.Equal(13.5m, steps[0].Amount);
        Assert.Equal(13.5m, steps[1].Amount);
    }

    // Working more than the full-time week earns nothing extra. The ratio is a
    // reduction only.
    [Fact]
    public void WorkingMoreThanTheFullTimeWeekDoesNotEnlargeTheSteps()
    {
        SicknessScheme scheme = Enhanced();

        IReadOnlyList<SicknessSchemeStep> steps = SicknessSchemes.StepsFor(
            scheme, Employee(daysPerWeek: 6), On("2026-06-01"));

        Assert.Equal(22m, steps[0].Amount);
    }

    [Fact]
    public void TheHoursFormulaProRatesOnWeeklyHoursInstead()
    {
        SicknessScheme scheme = Enhanced();
        scheme.PartTimeFormula = SicknessPartTimeFormula.HoursRatio;

        // Five days but half the hours: the days formula would give the full 22, the
        // hours formula halves it. That the two disagree is why the choice exists.
        IReadOnlyList<SicknessSchemeStep> steps = SicknessSchemes.StepsFor(
            scheme, Employee(daysPerWeek: 5, weeklyHours: 20), On("2026-06-01"));

        Assert.Equal(11m, steps[0].Amount);
    }

    [Fact]
    public void NoProrationLeavesPartTimeStaffOnTheFullSteps()
    {
        SicknessScheme scheme = Enhanced();
        scheme.PartTimeFormula = SicknessPartTimeFormula.NoProration;

        IReadOnlyList<SicknessSchemeStep> steps = SicknessSchemes.StepsFor(
            scheme, Employee(daysPerWeek: 1), On("2026-06-01"));

        Assert.Equal(22m, steps[0].Amount);
    }

    // ── units ───────────────────────────────────────────────────────────────

    // A step of four weeks is four of the *employee's* weeks. On a three-day week that
    // is twelve days, not twenty — converting at the scheme's week would hand a
    // part-timer nearly twice what they are owed.
    [Fact]
    public void WeeksConvertAtTheEmployeesOwnWeek()
    {
        SicknessScheme scheme = ServiceBased();
        SicknessSchemeEmployee employee = Employee("2023-06-01", daysPerWeek: 3);

        IReadOnlyList<SicknessSchemeStep> steps =
            SicknessSchemes.StepsFor(scheme, employee, On("2026-06-01"));

        // The band gives 4 weeks, pro-rated by 3/5 to 2.5 weeks, and 2.5 of their
        // three-day weeks is 7.5 days.
        Assert.Equal(2.5m, steps[0].Amount);
        Assert.Equal(7.5m, SicknessSchemes.ToDays(scheme, steps[0], employee));
    }

    // Hours divide by the length of one of their days: 37.5 hours on a 7.5-hour day is
    // five days.
    [Fact]
    public void HoursConvertByTheLengthOfTheirDay()
    {
        SicknessScheme scheme = Enhanced();
        scheme.Unit = EntitlementUnit.Hours;

        SicknessSchemeEmployee employee = Employee(daysPerWeek: 5, weeklyHours: 37.5m);

        Assert.Equal(
            5m,
            SicknessSchemes.ToDays(
                scheme,
                new SicknessSchemeStep { Label = "Full pay", Amount = 37.5m, PayPercent = 100 },
                employee));
    }

    [Fact]
    public void ContractedDaysAreAlreadyDays()
    {
        SicknessScheme scheme = Enhanced();

        Assert.Equal(
            22m,
            SicknessSchemes.ToDays(scheme, scheme.Steps[0], Employee(daysPerWeek: 3)));
    }

    // ── the window ──────────────────────────────────────────────────────────

    // A rolling window looks back from the day in question. Measured from a fixed point
    // instead, somebody could reset their entitlement by waiting for the calendar to
    // turn — which is the whole thing a rolling scheme exists to prevent.
    [Fact]
    public void ARollingWindowLooksBackFromTheDay()
    {
        SicknessScheme scheme = Enhanced();

        Assert.Equal(
            On("2025-06-15"),
            SicknessSchemes.PeriodStart(scheme, Employee(), On("2026-06-15")));
    }

    [Fact]
    public void ARollingWindowCanBeShorterThanAYear()
    {
        SicknessScheme scheme = Enhanced();
        scheme.RollingMonths = 6;

        Assert.Equal(
            On("2025-12-15"),
            SicknessSchemes.PeriodStart(scheme, Employee(), On("2026-06-15")));
    }

    // A leave-year scheme resets for everybody on the same day, which the company sets.
    [Fact]
    public void ALeaveYearWindowStartsOnTheCompanysOwnMonth()
    {
        SicknessScheme scheme = Enhanced();
        scheme.Period = EntitlementPeriod.LeaveYear;

        Assert.Equal(
            On("2026-01-01"),
            SicknessSchemes.PeriodStart(scheme, Employee(), On("2026-06-15")));

        Assert.Equal(
            On("2025-04-01"),
            SicknessSchemes.PeriodStart(
                scheme, Employee(), On("2026-02-10"), leaveYearStartMonth: 4));
    }

    // Service-based entitlement renews on each anniversary of joining, so the band and
    // the window move together.
    [Fact]
    public void AServiceWindowStartsOnTheAnniversaryOfJoining()
    {
        SicknessScheme scheme = ServiceBased();

        Assert.Equal(
            On("2026-03-01"),
            SicknessSchemes.PeriodStart(scheme, Employee("2018-03-01"), On("2026-06-15")));

        // Before this year's anniversary, the window is still last year's.
        Assert.Equal(
            On("2025-03-01"),
            SicknessSchemes.PeriodStart(scheme, Employee("2018-03-01"), On("2026-02-15")));
    }

    // Each spell afresh, so the window is the day itself and only that spell counts.
    [Fact]
    public void APerSpellWindowIsTheDayItself()
    {
        SicknessScheme scheme = Enhanced();
        scheme.Period = EntitlementPeriod.PerSpell;

        Assert.Equal(
            On("2026-06-15"),
            SicknessSchemes.PeriodStart(scheme, Employee(), On("2026-06-15")));
    }

    // ── eligibility ─────────────────────────────────────────────────────────

    [Fact]
    public void NobodyIsCoveredBeforeTheWaitingPeriodIsServed()
    {
        SicknessScheme scheme = Enhanced();

        string? reason = SicknessSchemes.IneligibleBecause(
            scheme, Employee("2026-05-18"), On("2026-06-01"));

        Assert.NotNull(reason);
        Assert.Contains("90", reason, StringComparison.Ordinal);
    }

    // Probation is its own exclusion, separate from the service days: somebody can have
    // served the ninety days and still be on an extended probation.
    [Fact]
    public void SomebodyOnProbationIsNotCoveredWhereTheSchemeExcludesThem()
    {
        SicknessScheme scheme = Enhanced();

        Assert.Equal(
            "On probation.",
            SicknessSchemes.IneligibleBecause(
                scheme, Employee(onProbation: true), On("2026-06-01")));
    }

    [Fact]
    public void ProbationDoesNotMatterWhereTheSchemeDoesNotExcludeIt()
    {
        SicknessScheme scheme = Enhanced();
        scheme.ExcludeProbation = false;

        Assert.Null(SicknessSchemes.IneligibleBecause(
            scheme, Employee(onProbation: true), On("2026-06-01")));
    }

    [Fact]
    public void AnEmploymentTypeOutsideTheAllowlistIsNotCovered()
    {
        SicknessScheme scheme = Enhanced();
        scheme.EmploymentTypeIds = [Guid.NewGuid()];

        Assert.Equal(
            "Employment type not covered by this scheme.",
            SicknessSchemes.IneligibleBecause(
                scheme, Employee(employmentTypeId: Guid.NewGuid()), On("2026-06-01")));
    }

    // Empty means everybody, which is the ordinary case. Read as "nobody", every
    // employee on every seeded scheme would be entitled to nothing.
    [Fact]
    public void AnEmptyEmploymentTypeListCoversEveryone()
    {
        SicknessScheme scheme = Enhanced();

        Assert.Null(SicknessSchemes.IneligibleBecause(
            scheme, Employee(employmentTypeId: Guid.NewGuid()), On("2026-06-01")));
    }

    // ── linked spells ───────────────────────────────────────────────────────

    // Two spells inside the linking window are one period of incapacity, so coming in
    // for a day does not restart the entitlement.
    [Fact]
    public void SpellsInsideTheLinkingWindowAreOnePeriod()
    {
        SicknessScheme scheme = Enhanced();

        Assert.True(SicknessSchemes.LinksTo(scheme, On("2026-04-10"), On("2026-04-20")));
        Assert.True(SicknessSchemes.LinksTo(scheme, On("2026-04-10"), On("2026-06-05")));
    }

    // And past it they are separate, which is what makes a new entitlement right.
    [Fact]
    public void SpellsBeyondTheLinkingWindowAreSeparate()
    {
        SicknessScheme scheme = Enhanced();

        Assert.False(SicknessSchemes.LinksTo(scheme, On("2026-04-10"), On("2026-06-06")));
    }

    // ── what absences consume ───────────────────────────────────────────────

    private static readonly HashSet<DayOfWeek> MondayToFriday =
    [
        DayOfWeek.Monday,
        DayOfWeek.Tuesday,
        DayOfWeek.Wednesday,
        DayOfWeek.Thursday,
        DayOfWeek.Friday,
    ];

    private static SicknessRecord Absence(
        string startDate,
        string? endDate,
        DayPortion startPortion = DayPortion.Full,
        DayPortion endPortion = DayPortion.Full) => new()
        {
            Id = Guid.NewGuid(),
            StartDate = On(startDate),
            EndDate = endDate is null ? null : On(endDate),
            StartPortion = startPortion,
            EndPortion = endPortion,
            ApprovalStatus = SicknessApprovalStatus.Approved,
            AbsenceState = AbsenceState.Returned,
        };

    private static SicknessUsage Consume(
        SicknessScheme scheme,
        SicknessSchemeEmployee employee,
        IEnumerable<SicknessRecord> records,
        string windowStart = "2026-01-01",
        string windowEnd = "2026-12-31",
        string asOf = "2026-12-31",
        IReadOnlySet<DateOnly>? holidays = null) =>
        SicknessSchemes.Consume(
            scheme,
            SicknessSchemes.StepsFor(scheme, employee, On(asOf)),
            employee,
            records,
            On(windowStart),
            On(windowEnd),
            On(asOf),
            MondayToFriday,
            holidays ?? new HashSet<DateOnly>());

    // A working week off: five days, and the weekend is not charged.
    [Fact]
    public void AWeekOffConsumesTheWorkingDaysOnly()
    {
        // Monday 1 June 2026 to Sunday 7 June: five working days.
        SicknessUsage usage = Consume(
            Enhanced(), Employee(), [Absence("2026-06-01", "2026-06-07")]);

        Assert.Equal(5m, usage.Used);
        Assert.Equal(5m, usage.PerStep[0]);
        Assert.Equal(0m, usage.PerStep[1]);
    }

    // Half days count half. Charging a full day for a morning off is the kind of error
    // that only shows up when somebody adds their own absences back up.
    [Fact]
    public void AHalfDayConsumesHalf()
    {
        SicknessUsage usage = Consume(
            Enhanced(),
            Employee(),
            [Absence("2026-06-01", "2026-06-01", startPortion: DayPortion.Am)]);

        Assert.Equal(0.5m, usage.Used);
    }

    // Spilling past the first step: 22 full-pay days then the rest at half.
    [Fact]
    public void AbsenceSpillsFromTheFirstStepIntoTheSecond()
    {
        // Six working weeks, which is thirty working days against a 22-day first step.
        SicknessUsage usage = Consume(
            Enhanced(), Employee(), [Absence("2026-06-01", "2026-07-12")]);

        Assert.Equal(30m, usage.Used);
        Assert.Equal(22m, usage.PerStep[0]);
        Assert.Equal(8m, usage.PerStep[1]);
    }

    // Past the last step, nothing more is consumed: those days are unpaid for want of
    // entitlement, and counting them would push "used" above what was ever granted.
    [Fact]
    public void DaysBeyondTheLastStepConsumeNothing()
    {
        SicknessScheme scheme = Enhanced();
        scheme.Steps =
        [
            new SicknessSchemeStep { Label = "Sick at full pay", Amount = 3, PayPercent = 100 },
        ];

        SicknessUsage usage = Consume(
            scheme, Employee(), [Absence("2026-06-01", "2026-06-12")]);

        Assert.Equal(3m, usage.Used);
        Assert.Equal(3m, usage.PerStep[0]);
    }

    // A waiting day consumes nothing. It is unpaid by design, so charging it would take
    // a day of entitlement the scheme deliberately withheld.
    [Fact]
    public void WaitingDaysConsumeNothing()
    {
        SicknessScheme scheme = Enhanced();
        scheme.WaitingDays = 3;

        SicknessUsage usage = Consume(
            scheme, Employee(), [Absence("2026-06-01", "2026-06-05")]);

        Assert.Equal(2m, usage.Used);
    }

    // And they start again on each new spell, which is what makes them a deterrent to
    // repeated short absences rather than a one-off charge.
    [Fact]
    public void WaitingDaysStartAgainOnEachSpell()
    {
        SicknessScheme scheme = Enhanced();
        scheme.WaitingDays = 2;

        SicknessUsage usage = Consume(
            scheme,
            Employee(),
            [
                Absence("2026-06-01", "2026-06-05"),
                Absence("2026-07-06", "2026-07-10"),
            ]);

        // Five working days each, less two waiting days each.
        Assert.Equal(6m, usage.Used);
    }

    // Absences outside the window do not count against it. A rolling scheme asked about
    // June should not be charged for last year's flu.
    [Fact]
    public void AbsencesOutsideTheWindowAreNotCounted()
    {
        SicknessUsage usage = Consume(
            Enhanced(),
            Employee(),
            [
                Absence("2025-06-02", "2025-06-06"),
                Absence("2026-06-01", "2026-06-05"),
            ]);

        Assert.Equal(5m, usage.Used);
    }

    // A bank holiday inside a spell is not a sick day where the holiday takes
    // precedence — somebody should not spend sick entitlement on a day the office was
    // shut.
    [Fact]
    public void APublicHolidayInsideASpellConsumesNothing()
    {
        HashSet<DateOnly> holidays = [On("2026-06-03")];

        SicknessUsage usage = Consume(
            Enhanced(),
            Employee(),
            [Absence("2026-06-01", "2026-06-05")],
            holidays: holidays);

        Assert.Equal(4m, usage.Used);
    }

    // And where the scheme says to ignore holidays, the day counts like any other. The
    // setting has to actually change the figure, or it is a switch that does nothing.
    [Fact]
    public void APublicHolidayCountsWhereTheSchemeIgnoresThem()
    {
        SicknessScheme scheme = Enhanced();
        scheme.PublicHolidays = PublicHolidayDuringSickness.Ignore;

        HashSet<DateOnly> holidays = [On("2026-06-03")];

        SicknessUsage usage = Consume(
            scheme,
            Employee(),
            [Absence("2026-06-01", "2026-06-05")],
            holidays: holidays);

        Assert.Equal(5m, usage.Used);
    }

    // An ongoing absence runs to the day asked about rather than forever.
    [Fact]
    public void AnOngoingAbsenceIsCountedUpToTheDayAsked()
    {
        SicknessUsage usage = Consume(
            Enhanced(),
            Employee(),
            [Absence("2026-06-01", null)],
            asOf: "2026-06-03",
            windowEnd: "2026-06-03");

        Assert.Equal(3m, usage.Used);
    }

    // A part-timer's steps are smaller, so the same absence exhausts them sooner. The
    // consumption has to read the pro-rated steps rather than the scheme's own.
    [Fact]
    public void ConsumptionUsesTheProRatedSteps()
    {
        SicknessScheme scheme = Enhanced();
        scheme.Steps =
        [
            new SicknessSchemeStep { Label = "Sick at full pay", Amount = 10, PayPercent = 100 },
        ];

        // Three days a week: ten days becomes six. Twelve working days of absence can
        // therefore only consume six.
        SicknessUsage usage = Consume(
            scheme, Employee(daysPerWeek: 3), [Absence("2026-06-01", "2026-06-16")]);

        Assert.Equal(6m, usage.Used);
    }

    // ── enrolment ───────────────────────────────────────────────────────────

    [Fact]
    public void TheEnrolmentCoveringADayIsTheOneSpanningIt()
    {
        Guid first = Guid.NewGuid();
        Guid second = Guid.NewGuid();

        List<SicknessSchemeEnrolment> enrolments =
        [
            new SicknessSchemeEnrolment
            {
                Id = Guid.NewGuid(),
                SchemeId = first,
                EffectiveFrom = On("2026-01-01"),
                EffectiveTo = On("2026-06-30"),
            },
            new SicknessSchemeEnrolment
            {
                Id = Guid.NewGuid(),
                SchemeId = second,
                EffectiveFrom = On("2026-07-01"),
            },
        ];

        Assert.Equal(first, SicknessSchemes.CoveringOn(enrolments, On("2026-06-30"))!.SchemeId);
        Assert.Equal(second, SicknessSchemes.CoveringOn(enrolments, On("2026-07-01"))!.SchemeId);
        Assert.Null(SicknessSchemes.CoveringOn(enrolments, On("2025-12-31")));
    }

    // Where two overlap, the one recorded later wins — a correction should not be
    // outvoted by the row it was meant to replace.
    [Fact]
    public void TheLaterEnrolmentWinsWhereTwoOverlap()
    {
        Guid later = Guid.NewGuid();

        List<SicknessSchemeEnrolment> enrolments =
        [
            new SicknessSchemeEnrolment
            {
                Id = Guid.NewGuid(),
                SchemeId = Guid.NewGuid(),
                EffectiveFrom = On("2026-01-01"),
            },
            new SicknessSchemeEnrolment
            {
                Id = Guid.NewGuid(),
                SchemeId = later,
                EffectiveFrom = On("2026-03-01"),
            },
        ];

        Assert.Equal(later, SicknessSchemes.CoveringOn(enrolments, On("2026-06-01"))!.SchemeId);
    }
}
