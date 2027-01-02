using Motee.Domain.Sickness;

namespace Motee.Tests.Unit;

// What a day of sickness is paid, and why.
//
// The rules are ported from the frontend's own engine (src/lib/sickness/sick-pay.ts),
// which has been working this out in the browser because there was no endpoint behind
// it. Sick pay is the figure somebody disputes on a payslip, so the two agreeing matters
// more here than almost anywhere: a backend that differs by half a day leaves nobody
// able to say which screen is right.
//
// Every case below is somewhere the plausible answer is the wrong one:
//
//   · Statutory pay is a top-up, not a second payment. A full-pay day owes none of it.
//   · Three days off is not a period of incapacity, however ill somebody was.
//   · Two spells close together are one period, so the waiting days are served once.
//   · A waiting day pays nothing and consumes nothing — charging entitlement for a day
//     the scheme withheld inflates what somebody has used.
//   · The rate that answers is the one in force on the day, not on the day it is asked.
//
// Written before the service.
public class SickPayTests
{
    private static readonly HashSet<DayOfWeek> MondayToFriday =
    [
        DayOfWeek.Monday,
        DayOfWeek.Tuesday,
        DayOfWeek.Wednesday,
        DayOfWeek.Thursday,
        DayOfWeek.Friday,
    ];

    private static DateOnly On(string date) => DateOnly.Parse(date);

    // The UK versions, as the frontend's table carries them. The 2026 row is the
    // Employment Rights Act 2025 arrangement: no waiting days, no earnings floor, and
    // pay capped at 80% of normal earnings.
    private static List<StatutorySickPayRate> UkRates() =>
    [
        Rate("2024-04-06", 116.75m, waitingDays: 3, lowerEarningsLimit: 123m),
        Rate("2025-04-06", 118.75m, waitingDays: 3, lowerEarningsLimit: 125m),
        Rate("2026-04-06", 123.25m, waitingDays: 0, earningsPercentCap: 80m),
    ];

    private static StatutorySickPayRate Rate(
        string effectiveFrom,
        decimal weeklyRate,
        int waitingDays = 0,
        decimal? lowerEarningsLimit = null,
        decimal? earningsPercentCap = null,
        int linkingDays = 56,
        int maxWeeks = 28,
        string? note = null) => new()
        {
            Id = Guid.NewGuid(),
            EffectiveFrom = On(effectiveFrom),
            WeeklyRate = weeklyRate,
            WaitingDays = waitingDays,
            LowerEarningsLimit = lowerEarningsLimit,
            EarningsPercentCap = earningsPercentCap,
            LinkingDays = linkingDays,
            MaxWeeks = maxWeeks,
            Note = note,
        };

    // Twenty-two days at full pay, then twenty-two at half — the frontend's own seed.
    private static SicknessScheme Enhanced(
        int waitingDays = 0,
        bool applyStatutory = true) => new()
        {
            Id = Guid.NewGuid(),
            Name = "Enhanced",
            Period = EntitlementPeriod.Rolling,
            RollingMonths = 12,
            Unit = EntitlementUnit.ContractedDays,
            FullTimeDaysPerWeek = 5,
            FullTimeWeeklyHours = 40,
            WaitingDays = waitingDays,
            ApplyStatutory = applyStatutory,
            Steps =
            [
                new SicknessSchemeStep { Label = "Full pay", Amount = 22, PayPercent = 100 },
                new SicknessSchemeStep { Label = "Half pay", Amount = 22, PayPercent = 50 },
            ],
        };

    // Deliberately tiny, so one working week crosses both steps and runs off the end.
    private static SicknessScheme TwoAndTwo() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Short",
        Period = EntitlementPeriod.Rolling,
        RollingMonths = 12,
        Unit = EntitlementUnit.ContractedDays,
        FullTimeDaysPerWeek = 5,
        FullTimeWeeklyHours = 40,
        ApplyStatutory = false,
        Steps =
        [
            new SicknessSchemeStep { Label = "Full pay", Amount = 2, PayPercent = 100 },
            new SicknessSchemeStep { Label = "Half pay", Amount = 2, PayPercent = 50 },
        ],
    };

    // No company steps at all, which is what "statutory only" means and is a real
    // configuration rather than an unfinished one.
    private static SicknessScheme StatutoryOnly() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Statutory only",
        Period = EntitlementPeriod.Rolling,
        RollingMonths = 12,
        Steps = [],
        ApplyStatutory = true,
    };

    private static SicknessSchemeEmployee Employee(decimal daysPerWeek = 5) => new()
    {
        StartDate = On("2018-03-01"),
        DaysPerWeek = daysPerWeek,
        WeeklyHours = daysPerWeek * 8,
    };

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

    private static SickPayRun Run(
        SicknessScheme? scheme,
        IReadOnlyList<SicknessRecord> records,
        decimal weeklyEarnings = 500m,
        IReadOnlyList<StatutorySickPayRate>? rates = null,
        SicknessSchemeEmployee? employee = null,
        string windowStart = "2024-01-01",
        string windowEnd = "2027-12-31",
        string asOf = "2027-12-31",
        IReadOnlySet<DateOnly>? holidays = null,
        bool eligible = true,
        string? ineligibleBecause = null)
    {
        SicknessSchemeEmployee person = employee ?? Employee();

        return SickPay.Walk(new SickPayRequest
        {
            Scheme = scheme,
            Steps = scheme is null
                ? []
                : SicknessSchemes.StepsFor(scheme, person, On(asOf)),
            Employee = person,
            Records = records,
            WindowStart = On(windowStart),
            WindowEnd = On(windowEnd),
            AsOf = On(asOf),
            WorkingDays = MondayToFriday,
            Holidays = holidays ?? new HashSet<DateOnly>(),
            WeeklyEarnings = weeklyEarnings,
            StatutoryRates = rates ?? [],
            Eligible = eligible,
            IneligibleBecause = ineligibleBecause,
        });
    }

    // ── company pay ─────────────────────────────────────────────────────────

    // £500 a week over five days is £100 a day, and a full-pay day is worth one of them.
    [Fact]
    public void AFullPayDayIsWorthADayOfTheirPay()
    {
        SickPayRun run = Run(Enhanced(), [Absence("2026-06-01", "2026-06-05")]);

        Assert.Equal(5, run.Days.Count);
        Assert.All(run.Days, day => Assert.Equal("Full pay", day.StepLabel));
        Assert.All(run.Days, day => Assert.Equal(100m, day.CompanyAmount));
        Assert.Equal(500m, run.Days.Sum(day => day.CompanyAmount));
    }

    // Half a day off is half a day's pay. The smallest unit anybody records, and the one
    // a part-time ratio keeps landing on.
    [Fact]
    public void AHalfDayIsPaidAtHalf()
    {
        SickPayRun run = Run(
            Enhanced(),
            [Absence("2026-06-01", "2026-06-01", startPortion: DayPortion.Am)]);

        SickPayDay day = Assert.Single(run.Days);

        Assert.Equal(0.5m, day.Portion);
        Assert.Equal(50m, day.CompanyAmount);
    }

    // The week walks down the steps in order: two days full, two half, then nothing. Read
    // per step rather than by running total, the third day would be a second full-pay
    // allowance.
    [Fact]
    public void ThePercentageFollowsTheStepEachDayFallsIn()
    {
        SickPayRun run = Run(TwoAndTwo(), [Absence("2026-06-01", "2026-06-05")]);

        Assert.Equal(
            new decimal[] { 100m, 100m, 50m, 50m, 0m },
            run.Days.Select(day => day.PayPercent));

        Assert.Equal(
            new decimal[] { 100m, 100m, 50m, 50m, 0m },
            run.Days.Select(day => day.CompanyAmount));
    }

    // Past the last step there is nothing left to pay, and the day says so rather than
    // naming a step that did not cover it.
    [Fact]
    public void OnceEveryStepIsSpentTheDayIsUnpaidAndSaysWhy()
    {
        SickPayRun run = Run(TwoAndTwo(), [Absence("2026-06-01", "2026-06-05")]);

        SickPayDay last = run.Days[^1];

        Assert.Equal(SickPay.Unpaid, last.StepLabel);
        Assert.Equal(0m, last.CompanyAmount);
        Assert.Contains("used up", last.Basis, StringComparison.Ordinal);

        // Four days of entitlement, four days consumed — the unpaid day charged nothing.
        Assert.Equal(4m, run.Usage.Used);
    }

    // A waiting day is unpaid and consumes nothing: charging entitlement for a day the
    // scheme deliberately withheld would inflate what somebody has used.
    [Fact]
    public void AWaitingDayPaysNothingAndConsumesNothing()
    {
        SickPayRun run = Run(Enhanced(waitingDays: 2), [Absence("2026-06-01", "2026-06-05")]);

        Assert.Equal(
            new decimal[] { 0m, 0m, 100m, 100m, 100m },
            run.Days.Select(day => day.CompanyAmount));
        Assert.Contains("waiting day", run.Days[0].Basis, StringComparison.Ordinal);
        Assert.Equal(3m, run.Usage.Used);
    }

    // Weekends and bank holidays are not sick days, so they are not priced at all — they
    // do not appear as £0 lines somebody has to explain.
    [Fact]
    public void WeekendsAndBankHolidaysAreNotPricedAtAll()
    {
        SickPayRun run = Run(
            Enhanced(),
            [Absence("2026-06-01", "2026-06-12")],
            holidays: new HashSet<DateOnly> { On("2026-06-03") });

        // Ten working days across the fortnight, less the holiday.
        Assert.Equal(9, run.Days.Count);
        Assert.DoesNotContain(run.Days, day => day.Date == On("2026-06-03"));
        Assert.DoesNotContain(run.Days, day => day.Date.DayOfWeek == DayOfWeek.Saturday);
    }

    // Somebody the scheme does not cover yet is paid nothing by it, and the day carries
    // the reason rather than an empty step.
    [Fact]
    public void SomebodyIneligibleIsPaidNothingByTheSchemeAndToldWhy()
    {
        SickPayRun run = Run(
            Enhanced(),
            [Absence("2026-06-01", "2026-06-05")],
            eligible: false,
            ineligibleBecause: "On probation.");

        Assert.All(run.Days, day => Assert.Equal(0m, day.CompanyAmount));
        Assert.All(run.Days, day => Assert.Contains(
            "On probation.", day.Basis, StringComparison.Ordinal));

        Assert.Equal(0m, run.Usage.Used);
    }

    // ── statutory pay ───────────────────────────────────────────────────────

    // Three days is not a period of incapacity, however ill somebody was. The rule is
    // four consecutive calendar days, and below it statutory pay does not arise.
    [Fact]
    public void AnAbsenceUnderFourDaysGetsNoStatutoryPay()
    {
        SickPayRun run = Run(
            StatutoryOnly(),
            [Absence("2026-06-01", "2026-06-03")],
            rates: UkRates());

        Assert.All(run.Days, day => Assert.Equal(0m, day.StatutoryAmount));
        Assert.All(run.Days, day => Assert.Contains(
            "not a period of incapacity", day.Basis, StringComparison.Ordinal));
    }

    // The statute's own waiting days, which are not the company's: three qualifying days
    // unpaid before statutory pay starts, under the rates in force before April 2026.
    [Fact]
    public void StatutoryWaitingDaysArePaidAtNothing()
    {
        SickPayRun run = Run(
            StatutoryOnly(),
            [Absence("2025-06-02", "2025-06-06")],
            rates: UkRates(),
            asOf: "2025-12-31");

        // £118.75 over five days is £23.75, and only the last two days of the week reach
        // it.
        Assert.Equal(
            new decimal[] { 0m, 0m, 0m, 23.75m, 23.75m },
            run.Days.Select(day => day.StatutoryAmount));
        Assert.Contains("waiting day", run.Days[0].Basis, StringComparison.Ordinal);
    }

    // Two spells within the linking period are one period of incapacity, so the waiting
    // days are served once. Without this somebody coming in for a week between two bouts
    // of the same illness loses three days' pay twice.
    [Fact]
    public void ASpellLinkedToTheOneBeforeDoesNotServeTheWaitingDaysAgain()
    {
        List<StatutorySickPayRate> rates = [Rate("2024-01-01", 125m, waitingDays: 3)];

        SickPayRun run = Run(
            StatutoryOnly(),
            [
                Absence("2026-06-01", "2026-06-05"),
                Absence("2026-06-15", "2026-06-19"),
            ],
            rates: rates);

        // The first spell serves the three days and is paid for two; the second, ten days
        // later, is paid in full.
        Assert.Equal(50m, run.Days.Where(day => day.Date < On("2026-06-08"))
            .Sum(day => day.StatutoryAmount));

        Assert.Equal(125m, run.Days.Where(day => day.Date > On("2026-06-08"))
            .Sum(day => day.StatutoryAmount));
    }

    // And where they are far enough apart to be separate illnesses, the waiting days are
    // served again — the same two spells, with only the linking period changed.
    [Fact]
    public void ButAnUnlinkedSpellServesThemAfresh()
    {
        List<StatutorySickPayRate> rates =
            [Rate("2024-01-01", 125m, waitingDays: 3, linkingDays: 5)];

        SickPayRun run = Run(
            StatutoryOnly(),
            [
                Absence("2026-06-01", "2026-06-05"),
                Absence("2026-06-15", "2026-06-19"),
            ],
            rates: rates);

        Assert.Equal(50m, run.Days.Where(day => day.Date > On("2026-06-08"))
            .Sum(day => day.StatutoryAmount));
    }

    // Earning too little to qualify is a reason, not a rate of zero: the day says so, so
    // nobody has to guess why the figure is blank.
    [Fact]
    public void EarningsBelowTheLowerEarningsLimitGetNoStatutoryPay()
    {
        SickPayRun run = Run(
            StatutoryOnly(),
            [Absence("2025-06-02", "2025-06-06")],
            weeklyEarnings: 100m,
            rates: UkRates(),
            asOf: "2025-12-31");

        Assert.All(run.Days, day => Assert.Equal(0m, day.StatutoryAmount));
        Assert.All(run.Days, day => Assert.Contains(
            "lower earnings limit", day.Basis, StringComparison.Ordinal));
    }

    // From April 2026 statutory pay is the lower of the flat rate and 80% of normal
    // earnings, so somebody on very little is not paid more while sick than at work.
    [Fact]
    public void TheEarningsCapHoldsStatutoryPayBelowTheFlatRate()
    {
        SickPayRun run = Run(
            StatutoryOnly(),
            [Absence("2026-06-01", "2026-06-05")],
            weeklyEarnings: 100m,
            rates: UkRates());

        // 80% of £100 is £80, well under the £123.25 flat rate, so £16 a day.
        Assert.All(run.Days, day => Assert.Equal(16m, day.StatutoryAmount));
    }

    // Statutory pay counts towards what the company owes rather than being paid on top of
    // it. A day on full pay that comfortably beats the statutory figure adds nothing.
    [Fact]
    public void StatutoryPayIsOnlyWhatItAddsAboveCompanyPay()
    {
        SickPayRun run = Run(
            Enhanced(),
            [Absence("2026-06-01", "2026-06-05")],
            rates: UkRates());

        Assert.All(run.Days, day => Assert.Equal(100m, day.CompanyAmount));
        Assert.All(run.Days, day => Assert.Equal(0m, day.StatutoryAmount));
    }

    // And where company pay falls below it, statutory tops the day up to the statutory
    // figure rather than being ignored.
    [Fact]
    public void AndTopsUpADayThatFallsBelowIt()
    {
        SicknessScheme thin = Enhanced();
        thin.Steps = [new SicknessSchemeStep { Label = "Token", Amount = 22, PayPercent = 10 }];

        SickPayRun run = Run(
            thin,
            [Absence("2026-06-01", "2026-06-05")],
            rates: [Rate("2024-01-01", 125m)]);

        // £10 from the company, £25 due by statute, so £15 on top.
        Assert.All(run.Days, day => Assert.Equal(10m, day.CompanyAmount));
        Assert.All(run.Days, day => Assert.Equal(15m, day.StatutoryAmount));
    }

    // The version in force on the day answers, not the one in force when the question is
    // asked. An absence spanning a rate change is paid at both.
    [Fact]
    public void TheRateInForceOnTheDayIsTheOneThatApplies()
    {
        SickPayRun run = Run(
            StatutoryOnly(),
            [Absence("2026-03-30", "2026-04-10")],
            rates: UkRates());

        // Before 6 April: the 2025 rate, whose three waiting days fall at the start.
        // After it: £123.25 over five days.
        Assert.Equal(24.65m, run.Days.Single(day => day.Date == On("2026-04-07")).StatutoryAmount);
        Assert.Equal(23.75m, run.Days.Single(day => day.Date == On("2026-04-03")).StatutoryAmount);
    }

    // A Nigerian scheme has no statutory pay behind it, and asking for it would invent a
    // payment that does not exist in law there.
    [Fact]
    public void ASchemeThatDoesNotApplyStatutoryPayGetsNone()
    {
        SickPayRun run = Run(
            Enhanced(applyStatutory: false),
            [Absence("2026-06-01", "2026-06-05")],
            rates: UkRates());

        Assert.All(run.Days, day => Assert.Equal(0m, day.StatutoryAmount));
    }

    // On no scheme at all is not an error: they get statutory pay alone, and no company
    // scheme answers for them.
    [Fact]
    public void SomebodyOnNoSchemeStillGetsStatutoryPay()
    {
        SickPayRun run = Run(
            scheme: null,
            [Absence("2026-06-01", "2026-06-05")],
            rates: UkRates());

        Assert.All(run.Days, day => Assert.Equal(0m, day.CompanyAmount));
        Assert.All(run.Days, day => Assert.Equal(24.65m, day.StatutoryAmount));
        Assert.All(run.Days, day => Assert.Contains(
            "Not enrolled", day.Basis, StringComparison.Ordinal));
    }

    // Statutory pay runs out, and the day after it does says so rather than reading as an
    // unexplained zero on a long-term absence.
    [Fact]
    public void StatutoryPayStopsAfterTheMaximumNumberOfWeeks()
    {
        SickPayRun run = Run(
            StatutoryOnly(),
            [Absence("2026-06-01", "2026-06-19")],
            rates: [Rate("2024-01-01", 125m, maxWeeks: 2)]);

        // Fifteen working days: two weeks of five paid, and the third week not.
        Assert.Equal(10, run.Days.Count(day => day.StatutoryAmount > 0m));
        Assert.Equal(250m, run.Days.Sum(day => day.StatutoryAmount));

        Assert.All(
            run.Days.Where(day => day.Date >= On("2026-06-15")),
            day => Assert.Contains("ends after", day.Basis, StringComparison.Ordinal));
    }

    // ── the walk answers both questions at once ─────────────────────────────

    // Entitlement and pay come off one walk, so what a day consumed and what it was worth
    // cannot disagree. Two loops over the same days would be two chances to.
    [Fact]
    public void WhatWasConsumedIsWhatWasPriced()
    {
        SickPayRun run = Run(Enhanced(), [Absence("2026-06-01", "2026-06-05")]);

        Assert.Equal(
            run.Days.Where(day => day.StepLabel != SickPay.Unpaid).Sum(day => day.Portion),
            run.Usage.Used);

        // And the entitlement reader's own entry point, which is this walk with the money
        // ignored, answers the same figure for the same absence.
        SicknessScheme scheme = Enhanced();
        SicknessSchemeEmployee employee = Employee();
        SicknessRecord absence = Absence("2026-06-01", "2026-06-05");

        Assert.Equal(
            SickPay.Walk(new SickPayRequest
            {
                Scheme = scheme,
                Steps = SicknessSchemes.StepsFor(scheme, employee, On("2027-12-31")),
                Employee = employee,
                Records = [absence],
                WindowStart = On("2024-01-01"),
                WindowEnd = On("2027-12-31"),
                AsOf = On("2027-12-31"),
                WorkingDays = MondayToFriday,
                Holidays = new HashSet<DateOnly>(),
            }).Usage.Used,
            SicknessSchemes.Consume(
                scheme,
                SicknessSchemes.StepsFor(scheme, employee, On("2027-12-31")),
                employee,
                [absence],
                On("2024-01-01"),
                On("2027-12-31"),
                On("2027-12-31"),
                MondayToFriday,
                new HashSet<DateOnly>()).Used);
    }

    // A part-timer's day is their own day, not a fifth of a full-time week — both halves
    // of the arithmetic divide by the same number.
    [Fact]
    public void APartTimersDayIsTheirOwnDay()
    {
        SickPayRun run = Run(
            Enhanced(),
            [Absence("2026-06-01", "2026-06-05")],
            weeklyEarnings: 300m,
            rates: [Rate("2024-01-01", 125m)],
            employee: Employee(daysPerWeek: 3));

        // £300 over three days is £100 a day, the same as the full-timer's, and statutory
        // divides by three as well.
        Assert.All(run.Days, day => Assert.Equal(100m, day.CompanyAmount));
    }
}
