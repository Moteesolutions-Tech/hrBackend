using Motee.Domain.Leave;

namespace Motee.Tests.Unit;

// The rules inside a leave scheme.
//
// Pure arithmetic over a declared package, and every one of these is a place where the
// obvious reading is wrong in a way that quietly changes somebody's entitlement rather
// than failing. Service increments are the clearest: read cumulatively instead of as
// bands, a ten-year employee gains days nobody agreed to and the figure still looks
// plausible on screen.
//
// Written before the service.
public class LeaveSchemeTests
{
    private static LeaveScheme Scheme(
        decimal fullTimeDays = 5,
        decimal maxServiceExtra = 0,
        params LeaveServiceIncrement[] increments) => new()
        {
            Id = Guid.NewGuid(),
            Name = "Standard",
            FullTimeDaysPerWeek = fullTimeDays,
            MaxServiceExtraDays = maxServiceExtra,
            ServiceIncrements = [.. increments],
        };

    // ── entitlements ────────────────────────────────────────────────────────

    // Null, not zero. A scheme that says nothing about study leave has no opinion on
    // it, and the policy default answers instead — whereas zero would mean "this
    // scheme grants none", which is a different statement and would silently cancel an
    // entitlement the tenant still has on the policy.
    [Fact]
    public void ASchemeSilentOnALeaveTypeReturnsNullRatherThanZero()
    {
        LeaveScheme scheme = Scheme();

        Assert.Null(LeaveSchemes.EntitlementFor(scheme, Guid.NewGuid()));
    }

    [Fact]
    public void AnEntitlementIsFoundByLeaveType()
    {
        Guid annual = Guid.NewGuid();
        LeaveScheme scheme = Scheme();

        scheme.Entitlements =
        [
            new LeaveSchemeEntitlement { LeaveTypeId = annual, Amount = 25 },
        ];

        Assert.Equal(25, LeaveSchemes.EntitlementFor(scheme, annual)!.Amount);
    }

    // Weeks are how a UK contract states it — "5.6 weeks" is the statutory minimum —
    // so the conversion has to use the scheme's own full-time week rather than
    // assuming five days.
    [Fact]
    public void AnEntitlementInWeeksConvertsUsingTheSchemesFullTimeWeek()
    {
        LeaveScheme five = Scheme(fullTimeDays: 5);
        LeaveScheme four = Scheme(fullTimeDays: 4);

        LeaveSchemeEntitlement weeks = new()
        {
            LeaveTypeId = Guid.NewGuid(),
            Amount = 5.6m,
            Unit = LeaveUnit.Weeks,
        };

        Assert.Equal(28m, LeaveSchemes.DaysOf(five, weeks));
        Assert.Equal(22.4m, LeaveSchemes.DaysOf(four, weeks));
    }

    [Fact]
    public void AnEntitlementInDaysIsLeftAlone()
    {
        LeaveSchemeEntitlement days = new() { LeaveTypeId = Guid.NewGuid(), Amount = 25 };

        Assert.Equal(25m, LeaveSchemes.DaysOf(Scheme(fullTimeDays: 4), days));
    }

    // ── service increments ──────────────────────────────────────────────────

    // Bands, not a running total. "+1 after 2 years, +2 after 5" means five years
    // earns two days — not three. Summing the bands passed is the obvious mistake and
    // it inflates every long server's allowance without anything looking wrong.
    [Fact]
    public void ServiceIncrementsAreBandsRatherThanCumulative()
    {
        LeaveScheme scheme = Scheme(
            increments:
            [
                new LeaveServiceIncrement { AfterYears = 2, ExtraDays = 1 },
                new LeaveServiceIncrement { AfterYears = 5, ExtraDays = 2 },
                new LeaveServiceIncrement { AfterYears = 10, ExtraDays = 5 },
            ]);

        Assert.Equal(0m, LeaveSchemes.ServiceExtraDays(scheme, 1));
        Assert.Equal(1m, LeaveSchemes.ServiceExtraDays(scheme, 2));
        Assert.Equal(1m, LeaveSchemes.ServiceExtraDays(scheme, 4));
        Assert.Equal(2m, LeaveSchemes.ServiceExtraDays(scheme, 5));
        Assert.Equal(2m, LeaveSchemes.ServiceExtraDays(scheme, 9));
        Assert.Equal(5m, LeaveSchemes.ServiceExtraDays(scheme, 10));

        // And still the highest band for somebody well past it, not the sum.
        Assert.Equal(5m, LeaveSchemes.ServiceExtraDays(scheme, 30));
    }

    [Fact]
    public void AnEmployeeBelowEveryBandEarnsNothing() =>
        Assert.Equal(
            0m,
            LeaveSchemes.ServiceExtraDays(
                Scheme(increments: [new LeaveServiceIncrement { AfterYears = 3, ExtraDays = 2 }]),
                completedYears: 0));

    [Fact]
    public void ASchemeWithNoIncrementsEarnsNothing() =>
        Assert.Equal(0m, LeaveSchemes.ServiceExtraDays(Scheme(), completedYears: 20));

    // The cap is why MaxServiceExtraDays exists: without it a thirty-year employee
    // accrues an allowance the company never meant to offer.
    [Fact]
    public void TheCapLimitsTheServiceExtra()
    {
        LeaveScheme scheme = Scheme(
            maxServiceExtra: 3,
            increments: [new LeaveServiceIncrement { AfterYears = 10, ExtraDays = 5 }]);

        Assert.Equal(3m, LeaveSchemes.ServiceExtraDays(scheme, 15));
    }

    // Zero means no cap rather than "cap at zero", which would make every increment
    // worthless on a scheme nobody had thought to cap.
    [Fact]
    public void ACapOfZeroMeansUncapped()
    {
        LeaveScheme scheme = Scheme(
            maxServiceExtra: 0,
            increments: [new LeaveServiceIncrement { AfterYears = 10, ExtraDays = 5 }]);

        Assert.Equal(5m, LeaveSchemes.ServiceExtraDays(scheme, 15));
    }

    // ── enrolment, which is dated ───────────────────────────────────────────

    private static LeaveSchemeEnrolment On(
        Guid schemeId,
        DateOnly from,
        DateOnly? to = null) => new()
        {
            Id = Guid.NewGuid(),
            SchemeId = schemeId,
            EffectiveFrom = from,
            EffectiveTo = to,
        };

    // Moving somebody between schemes mid-year is a fact with a date on it. Last
    // year's balance has to stay computable on the scheme they were actually on, so
    // the enrolment is resolved against the day being asked about.
    [Fact]
    public void TheEnrolmentCoveringADayIsTheOneInForceThen()
    {
        Guid oldScheme = Guid.NewGuid();
        Guid newScheme = Guid.NewGuid();

        LeaveSchemeEnrolment[] history =
        [
            On(oldScheme, new DateOnly(2024, 1, 1), new DateOnly(2026, 3, 31)),
            On(newScheme, new DateOnly(2026, 4, 1)),
        ];

        Assert.Equal(
            oldScheme,
            LeaveSchemes.CoveringOn(history, new DateOnly(2025, 6, 1))!.SchemeId);

        Assert.Equal(
            newScheme,
            LeaveSchemes.CoveringOn(history, new DateOnly(2026, 6, 1))!.SchemeId);
    }

    [Fact]
    public void ADayBeforeAnyEnrolmentIsCoveredByNothing() =>
        Assert.Null(LeaveSchemes.CoveringOn(
            [On(Guid.NewGuid(), new DateOnly(2026, 1, 1))],
            new DateOnly(2025, 12, 31)));

    [Fact]
    public void ADayAfterAnEnrolmentEndedIsCoveredByNothing() =>
        Assert.Null(LeaveSchemes.CoveringOn(
            [On(Guid.NewGuid(), new DateOnly(2024, 1, 1), new DateOnly(2025, 12, 31))],
            new DateOnly(2026, 1, 1)));

    // Both ends are inclusive: somebody enrolled from the first of April is on that
    // scheme on the first of April, and an off-by-one here would put a day of leave on
    // the wrong allowance.
    [Fact]
    public void BothEndsOfAnEnrolmentAreInclusive()
    {
        Guid scheme = Guid.NewGuid();

        LeaveSchemeEnrolment[] one =
        [
            On(scheme, new DateOnly(2026, 4, 1), new DateOnly(2027, 3, 31)),
        ];

        Assert.NotNull(LeaveSchemes.CoveringOn(one, new DateOnly(2026, 4, 1)));
        Assert.NotNull(LeaveSchemes.CoveringOn(one, new DateOnly(2027, 3, 31)));
    }

    // Where two rows overlap, the one recorded as starting later wins — a correction
    // entered afterwards should take effect rather than being shadowed by the row it
    // was meant to replace.
    [Fact]
    public void TheLaterEnrolmentWinsWhereTwoOverlap()
    {
        Guid superseded = Guid.NewGuid();
        Guid correction = Guid.NewGuid();

        LeaveSchemeEnrolment[] overlapping =
        [
            On(superseded, new DateOnly(2026, 1, 1)),
            On(correction, new DateOnly(2026, 6, 1)),
        ];

        Assert.Equal(
            correction,
            LeaveSchemes.CoveringOn(overlapping, new DateOnly(2026, 7, 1))!.SchemeId);
    }

    [Fact]
    public void NoEnrolmentsCoverNothing() =>
        Assert.Null(LeaveSchemes.CoveringOn([], new DateOnly(2026, 6, 1)));
}
