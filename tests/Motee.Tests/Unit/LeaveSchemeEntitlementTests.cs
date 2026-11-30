using Motee.Domain.Leave;

namespace Motee.Tests.Unit;

// The leave *scheme* entitlement engine — LeaveEntitlements.
//
// Not to be confused with LeaveEntitlementTests beside this, which covers
// LeaveEntitlement: the older helper that accrues a single policy figure and is still
// what answers for anybody not enrolled on a scheme. Two names a letter apart, so the
// distinction is spelt out here rather than left to be rediscovered.
//
// Every case here is ported from the frontend's own test file
// (src/lib/leave/schemes.test.ts) with the same scheme, the same dates and the same
// expected number. That is deliberate: the entitlement shown on the leave screen is
// computed in the browser today, and when it starts coming from here the two have to
// agree to the day. A backend that is merely reasonable and disagrees by a day is
// worse than one that is wrong in the same way as the client, because nobody can tell
// which figure is the entitlement.
//
// The scheme below is the frontend's UK "Standard UK Holiday Scheme" seed, field for
// field, so a number that drifts shows up as a failure rather than as a discrepancy
// somebody notices on a payslip.
//
// Written before the engine.
public class LeaveSchemeEntitlementTests
{
    private static readonly Guid Annual = Guid.Parse("00000000-0000-0000-0000-00000000a001");
    private static readonly Guid Maternity = Guid.Parse("00000000-0000-0000-0000-00000000a002");
    private static readonly Guid Study = Guid.Parse("00000000-0000-0000-0000-00000000a003");

    private static LeaveScheme UkStandard() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Standard UK Holiday Scheme",
        LeaveYearStartMonth = 1,
        PublicHolidays = PublicHolidayTreatment.Included,
        FullTimeDaysPerWeek = 5,
        FullTimeWeeklyHours = 37.5m,
        PartTimeFormula = LeavePartTimeFormula.DaysRatio,
        MaxServiceExtraDays = 5,
        Entitlements =
        [
            new LeaveSchemeEntitlement
            {
                LeaveTypeId = Annual,
                Amount = 28,
                CarryOverMax = 5,
                CarryOverExpiryMonths = 3,
            },
            new LeaveSchemeEntitlement
            {
                LeaveTypeId = Maternity,
                Amount = 52,
                Unit = LeaveUnit.Weeks,
                ProRataJoiners = false,
            },
            new LeaveSchemeEntitlement { LeaveTypeId = Study, Amount = 5 },
        ],
        ServiceIncrements =
        [
            new LeaveServiceIncrement { AfterYears = 2, ExtraDays = 1 },
            new LeaveServiceIncrement { AfterYears = 3, ExtraDays = 2 },
            new LeaveServiceIncrement { AfterYears = 4, ExtraDays = 3 },
            new LeaveServiceIncrement { AfterYears = 5, ExtraDays = 4 },
            new LeaveServiceIncrement { AfterYears = 6, ExtraDays = 5 },
        ],
    };

    // The Nigerian "Contract Staff Leave Scheme" seed: the one that accrues.
    private static LeaveScheme NigerianContract() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Contract Staff Leave Scheme",
        LeaveYearStartMonth = 1,
        FullTimeDaysPerWeek = 5,
        FullTimeWeeklyHours = 37.5m,
        Entitlements =
        [
            new LeaveSchemeEntitlement
            {
                LeaveTypeId = Annual,
                Amount = 15,
                Accrual = AccrualMethod.Monthly,
            },
        ],
    };

    private static LeaveSchemeEmployee FullTimer(
        string startDate = "2018-03-01",
        decimal daysPerWeek = 5,
        decimal weeklyHours = 37.5m,
        Guid? employmentTypeId = null) => new()
        {
            StartDate = DateOnly.Parse(startDate),
            DaysPerWeek = daysPerWeek,
            WeeklyHours = weeklyHours,
            EmploymentTypeId = employmentTypeId,
        };

    private static LeaveEntitlementLine Line(LeaveEntitlementResult result, Guid leaveTypeId) =>
        result.Lines.Single(line => line.LeaveTypeId == leaveTypeId);

    private static LeaveEntitlementResult Calculate(
        LeaveScheme scheme,
        LeaveSchemeEmployee employee,
        string asOf,
        IEnumerable<LeaveTaken>? taken = null,
        IReadOnlyDictionary<Guid, decimal>? lastYearRemaining = null) =>
        LeaveEntitlements.Calculate(new LeaveEntitlementQuery
        {
            Scheme = scheme,
            Employee = employee,
            Taken = [.. taken ?? []],
            AsOf = DateOnly.Parse(asOf),
            ServiceIncrementLeaveTypeId = Annual,
            LastYearRemaining = lastYearRemaining,
        });

    // ── the leave year ──────────────────────────────────────────────────────

    // A leave year starting in April means February 2026 falls in the year that began
    // in April 2025. Getting this backwards puts a booking in the wrong year, which
    // charges it against an allowance it was never meant to touch.
    [Fact]
    public void TheLeaveYearStartsOnTheSchemesOwnMonth()
    {
        Assert.Equal(
            (DateOnly.Parse("2026-01-01"), DateOnly.Parse("2026-12-31")),
            LeaveEntitlements.LeaveYearOn(DateOnly.Parse("2026-10-17"), 1));

        Assert.Equal(
            (DateOnly.Parse("2025-04-01"), DateOnly.Parse("2026-03-31")),
            LeaveEntitlements.LeaveYearOn(DateOnly.Parse("2026-02-10"), 4));
    }

    // ── service ─────────────────────────────────────────────────────────────

    // Eight years' service on a scheme whose bands run to +5 after six years: five
    // extra days, capped, not the fifteen a cumulative reading would produce.
    [Fact]
    public void LengthOfServiceAddsDaysUpToTheCap()
    {
        LeaveEntitlementResult result = Calculate(UkStandard(), FullTimer(), "2026-10-17");

        LeaveEntitlementLine annual = Line(result, Annual);

        Assert.Equal(28m, annual.Base);
        Assert.Equal(5m, annual.ServiceExtra);
        Assert.Equal(33m, annual.Entitlement);
    }

    // Service increments are annual leave's alone. Applied to every type, a long
    // server's maternity entitlement would grow with their time at the company, which
    // is not a thing any scheme says.
    [Fact]
    public void ServiceDaysAreAddedToAnnualLeaveOnly()
    {
        LeaveEntitlementResult result = Calculate(UkStandard(), FullTimer(), "2026-10-17");

        Assert.Equal(0m, Line(result, Study).ServiceExtra);
        Assert.Equal(0m, Line(result, Maternity).ServiceExtra);
    }

    // ── part-time ───────────────────────────────────────────────────────────

    // Three days a week on a five-day scheme: 28 × 3/5 = 16.8, which is not a bookable
    // number of days. Rounded to the nearest half day, as the client does.
    [Fact]
    public void PartTimeStaffAreProRatedByDaysWorked()
    {
        LeaveEntitlementResult result = Calculate(
            UkStandard(), FullTimer("2025-01-01", daysPerWeek: 3), "2026-10-17");

        Assert.Equal(17m, Line(result, Annual).Base);
    }

    // Somebody contracted for more than the full-time week does not earn extra leave
    // by it. The ratio is capped at one.
    [Fact]
    public void WorkingMoreThanTheFullTimeWeekDoesNotRaiseTheAllowance()
    {
        LeaveEntitlementResult result = Calculate(
            UkStandard(), FullTimer("2025-01-01", daysPerWeek: 6), "2026-10-17");

        Assert.Equal(28m, Line(result, Annual).Base);
    }

    // The hours formula is the fairer one where somebody works five short days rather
    // than three long ones, and the scheme chooses which applies.
    [Fact]
    public void TheHoursFormulaProRatesOnWeeklyHoursInstead()
    {
        LeaveScheme scheme = UkStandard();
        scheme.PartTimeFormula = LeavePartTimeFormula.HoursRatio;

        // Five days but half hours: the days formula would give the full 28, the hours
        // formula halves it. That the two disagree is the whole reason the choice exists.
        LeaveEntitlementResult result = Calculate(
            scheme,
            FullTimer("2025-01-01", daysPerWeek: 5, weeklyHours: 18.75m),
            "2026-10-17");

        Assert.Equal(14m, Line(result, Annual).Base);
    }

    [Fact]
    public void NoProrationLeavesPartTimeStaffOnTheFullAllowance()
    {
        LeaveScheme scheme = UkStandard();
        scheme.PartTimeFormula = LeavePartTimeFormula.NoProration;

        LeaveEntitlementResult result = Calculate(
            scheme, FullTimer("2025-01-01", daysPerWeek: 1), "2026-10-17");

        Assert.Equal(28m, Line(result, Annual).Base);
    }

    // ── joiners ─────────────────────────────────────────────────────────────

    // Joining in July leaves six of the twelve months, so half the allowance.
    [Fact]
    public void JoinersPartWayThroughTheYearGetTheMonthsThatRemain()
    {
        LeaveEntitlementResult result = Calculate(
            UkStandard(), FullTimer("2026-07-01"), "2026-10-17");

        Assert.Equal(14m, Line(result, Annual).Entitlement);
    }

    // Maternity is not a bank that runs down with the calendar: it is a block of time
    // around one event, so the scheme switches the pro-rata off and a July joiner is
    // entitled to the whole of it.
    [Fact]
    public void ATypeWithTheProRataOffIgnoresTheJoinDate()
    {
        LeaveEntitlementResult result = Calculate(
            UkStandard(), FullTimer("2026-07-01"), "2026-10-17");

        Assert.Equal(260m, Line(result, Maternity).Entitlement);
    }

    // ── taken and booked ────────────────────────────────────────────────────

    // Approved days are taken, pending days are booked, and last year's are neither.
    // Counting a December booking from the previous leave year against this one is the
    // mistake that makes a balance drift by exactly the days somebody took at
    // Christmas.
    [Fact]
    public void TakenAndBookedCountThisLeaveYearOnly()
    {
        LeaveEntitlementResult result = Calculate(
            UkStandard(),
            FullTimer("2025-06-01"),
            "2026-10-17",
            taken:
            [
                Taken("2026-03-02", 5, approved: true),
                Taken("2026-11-02", 2, approved: false),
                Taken("2025-12-01", 4, approved: true),
            ]);

        LeaveEntitlementLine annual = Line(result, Annual);

        Assert.Equal(28m, annual.Entitlement);
        Assert.Equal(5m, annual.Taken);
        Assert.Equal(2m, annual.Booked);
        Assert.Equal(21m, annual.Remaining);
    }

    // ── carry-over ──────────────────────────────────────────────────────────

    // Nine days unused last year against a cap of five: five carry, and they expire
    // three months into the new year. An uncapped or non-expiring carry-over is how an
    // employer accrues a liability nobody chose.
    [Fact]
    public void UnusedDaysCarryOverCappedAndThenExpire()
    {
        Dictionary<Guid, decimal> lastYear = new() { [Annual] = 9m };

        LeaveEntitlementResult early = Calculate(
            UkStandard(), FullTimer("2025-06-01"), "2026-02-10", lastYearRemaining: lastYear);

        Assert.Equal(5m, Line(early, Annual).CarriedOver);

        LeaveEntitlementResult late = Calculate(
            UkStandard(), FullTimer("2025-06-01"), "2026-05-10", lastYearRemaining: lastYear);

        Assert.Equal(0m, Line(late, Annual).CarriedOver);
    }

    // A negative figure from last year is not a carry-over debt. Somebody who overdrew
    // their allowance starts the year at zero, not below it — the overdraw is dealt
    // with where it happened, not silently rolled forward.
    [Fact]
    public void ANegativeBalanceFromLastYearCarriesNothing()
    {
        LeaveEntitlementResult result = Calculate(
            UkStandard(),
            FullTimer("2025-06-01"),
            "2026-02-10",
            lastYearRemaining: new Dictionary<Guid, decimal> { [Annual] = -3m });

        Assert.Equal(0m, Line(result, Annual).CarriedOver);
    }

    // ── accrual ─────────────────────────────────────────────────────────────

    // Fifteen days accruing monthly, three months into the year: the entitlement is
    // still the full fifteen, but only a quarter of it has built up. Both figures
    // matter, and conflating them either blocks a booking somebody is entitled to make
    // or allows one they have not earned.
    [Fact]
    public void MonthlyAccrualBuildsUpThroughTheYear()
    {
        LeaveEntitlementResult result = Calculate(
            NigerianContract(), FullTimer("2020-01-01"), "2026-03-15");

        LeaveEntitlementLine annual = Line(result, Annual);

        Assert.Equal(15m, annual.Entitlement);
        Assert.Equal(4m, annual.Available);
    }

    // Five months into a fifteen-day accruing year is 6.25 days, which rounds to 6.5
    // and not to 6.
    //
    // This one pins the rounding mode rather than the arithmetic. .NET rounds midpoints
    // to even by default, so 12.5 half-days becomes 12 and the employee is shown 6 days
    // where the browser shows 6.5. Half a day is a real booking, and two screens
    // disagreeing about whether it exists is the kind of defect nobody can reproduce.
    [Fact]
    public void HalfDaysRoundUpAtTheMidpointAsTheClientDoes()
    {
        LeaveEntitlementResult result = Calculate(
            NigerianContract(), FullTimer("2020-01-01"), "2026-05-15");

        Assert.Equal(6.5m, Line(result, Annual).Available);
    }

    // Upfront is the whole allowance on day one of the leave year, so available and
    // entitlement are the same number.
    [Fact]
    public void UpfrontAccrualMakesTheWholeAllowanceAvailableAtOnce()
    {
        LeaveEntitlementResult result = Calculate(
            UkStandard(), FullTimer(), "2026-01-02");

        LeaveEntitlementLine annual = Line(result, Annual);

        Assert.Equal(annual.Entitlement, annual.Available);
    }

    // ── eligibility ─────────────────────────────────────────────────────────

    // Sixteen days into a job on a scheme with a ninety-day waiting period: entitled
    // to nothing yet, and the reason says so rather than leaving somebody to guess why
    // the screen reads zero.
    [Fact]
    public void NothingIsEntitledBeforeTheWaitingPeriodIsServed()
    {
        LeaveScheme scheme = UkStandard();
        scheme.MinServiceDays = 90;

        LeaveEntitlementResult result = Calculate(
            scheme, FullTimer("2026-10-01"), "2026-10-17");

        Assert.False(result.Eligible);
        Assert.NotNull(result.Reason);
        Assert.Equal(0m, Line(result, Annual).Entitlement);
    }

    // An allowlist of employment types means the scheme is offered to those only —
    // a scheme that exists for permanent staff should not quietly cover a contractor.
    [Fact]
    public void AnEmploymentTypeOutsideTheAllowlistIsNotCovered()
    {
        LeaveScheme scheme = UkStandard();
        scheme.EmploymentTypeIds = [Guid.NewGuid()];

        LeaveEntitlementResult result = Calculate(
            scheme, FullTimer(employmentTypeId: Guid.NewGuid()), "2026-10-17");

        Assert.False(result.Eligible);
        Assert.Equal(0m, Line(result, Annual).Entitlement);
    }

    // Empty means everybody, which is the ordinary case. Read as "nobody", every
    // employee on every seeded scheme would be entitled to nothing.
    [Fact]
    public void AnEmptyEmploymentTypeListCoversEveryone()
    {
        LeaveEntitlementResult result = Calculate(
            UkStandard(), FullTimer(employmentTypeId: Guid.NewGuid()), "2026-10-17");

        Assert.True(result.Eligible);
        Assert.Equal(33m, Line(result, Annual).Entitlement);
    }

    // Days already taken by somebody not eligible are still owed back. Showing zero
    // would hide an overdraw that payroll has to settle on exit.
    [Fact]
    public void DaysTakenWhileIneligibleShowAsNegative()
    {
        LeaveScheme scheme = UkStandard();
        scheme.MinServiceDays = 90;

        LeaveEntitlementResult result = Calculate(
            scheme,
            FullTimer("2026-10-01"),
            "2026-10-17",
            taken: [Taken("2026-10-05", 3, approved: true)]);

        Assert.Equal(-3m, Line(result, Annual).Remaining);
    }

    // ── units ───────────────────────────────────────────────────────────────

    // A weeks allowance converts using the scheme's own week, not a five-day
    // assumption. On a four-day week, 52 weeks is 208 days.
    [Fact]
    public void WeeksConvertUsingTheSchemesOwnWeek()
    {
        LeaveScheme scheme = UkStandard();
        scheme.FullTimeDaysPerWeek = 4;

        LeaveEntitlementResult result = Calculate(
            scheme, FullTimer("2025-01-01", daysPerWeek: 4), "2026-10-17");

        Assert.Equal(208m, Line(result, Maternity).Base);
    }

    // ── the whole scheme ────────────────────────────────────────────────────

    // Every entitlement in the scheme gets a line, including the ones nobody has
    // touched. A screen that lists only the types with activity is a screen where an
    // employee cannot find out they have study leave.
    [Fact]
    public void EveryEntitlementInTheSchemeGetsALine()
    {
        LeaveEntitlementResult result = Calculate(UkStandard(), FullTimer(), "2026-10-17");

        Assert.Equal(3, result.Lines.Count);
    }

    private static LeaveTaken Taken(string startDate, decimal days, bool approved) => new()
    {
        LeaveTypeId = Annual,
        StartDate = DateOnly.Parse(startDate),
        TotalDays = days,
        Approved = approved,
    };
}
