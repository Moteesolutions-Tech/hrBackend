using Motee.Domain.Attendance;

namespace Motee.Tests.Unit;

// What lateness costs, and when somebody counts as away from their desk.
//
// Four of these pin a distinction that is easy to collapse and expensive to get wrong:
//
//   · A rule that is off is not a rule set to zero. Both cost nothing today; only one
//     of them starts costing money when somebody edits the amount.
//   · Grace is leeway, so the grace minute itself is not late.
//   · A single missed prompt is not absence — a meeting is not a disappearance — which
//     is why the threshold exists and why zero is refused.
//   · A prompt's response window is captured when it is sent, so shortening the
//     setting cannot retroactively mark answered prompts missed.
//
// Written before the service.
public class AttendancePolicyTests
{
    private static DeductionRule Rule(
        bool enabled = true,
        DeductionBasis basis = DeductionBasis.Flat,
        decimal amount = 2000) =>
        new() { Enabled = enabled, Basis = basis, Amount = amount };

    // ── what a lapse costs ──────────────────────────────────────────────────

    [Fact]
    public void AFlatRuleCostsItsAmount()
    {
        Assert.Equal(2000m, AttendancePolicies.Deduction(Rule(), dailyRate: 15000m));
    }

    [Fact]
    public void APercentageRuleCostsThatShareOfTheDay()
    {
        Assert.Equal(
            7500m,
            AttendancePolicies.Deduction(
                Rule(basis: DeductionBasis.PercentOfDailyRate, amount: 50m),
                dailyRate: 15000m));
    }

    // A rule that is off costs nothing however large its amount. The amount is
    // somebody's previous setting, kept so turning the rule back on restores it.
    [Fact]
    public void ARuleThatIsOffCostsNothing()
    {
        Assert.Equal(
            0m,
            AttendancePolicies.Deduction(Rule(enabled: false, amount: 50000m), 15000m));
    }

    // A percentage above a hundred cannot cost more than the day. Clamped rather than
    // refused at this point, because the save already refuses it — and arithmetic that
    // throws on bad stored data takes the screen down instead of showing a figure.
    [Fact]
    public void APercentageIsCappedAtTheWholeDay()
    {
        Assert.Equal(
            15000m,
            AttendancePolicies.Deduction(
                Rule(basis: DeductionBasis.PercentOfDailyRate, amount: 150m), 15000m));
    }

    [Fact]
    public void ADeductionIsNeverNegative()
    {
        Assert.Equal(0m, AttendancePolicies.Deduction(Rule(amount: -500m), 15000m));
    }

    // ── lateness ────────────────────────────────────────────────────────────

    // Grace is leeway: nine minutes' grace forgives nine minutes, and the tenth is
    // late. Reading it the other way docks somebody for arriving exactly on the limit
    // the company told them they had.
    [Fact]
    public void TheGraceMinuteItselfIsNotLate()
    {
        TimeOnly start = new(9, 0);

        Assert.False(AttendancePolicies.IsLate(start, new TimeOnly(9, 9), graceMinutes: 9));
        Assert.True(AttendancePolicies.IsLate(start, new TimeOnly(9, 10), graceMinutes: 9));
    }

    [Fact]
    public void ArrivingEarlyIsNotLate()
    {
        Assert.False(AttendancePolicies.IsLate(new TimeOnly(9, 0), new TimeOnly(8, 45), 10));
    }

    [Fact]
    public void NoGraceMeansTheMinuteAfterTheStartIsLate()
    {
        Assert.True(AttendancePolicies.IsLate(new TimeOnly(9, 0), new TimeOnly(9, 1), 0));
        Assert.False(AttendancePolicies.IsLate(new TimeOnly(9, 0), new TimeOnly(9, 0), 0));
    }

    // ── saving a deduction policy ───────────────────────────────────────────

    [Fact]
    public void ASoundPolicyIsAccepted()
    {
        Assert.Equal(
            AttendancePolicyRefusal.None,
            AttendancePolicies.Refusal(10, Rule(), Rule(), Rule()));
    }

    // Negative grace is not leeway, it is a penalty for arriving on time.
    [Fact]
    public void NegativeGraceIsRefused()
    {
        Assert.Equal(
            AttendancePolicyRefusal.GraceNegative,
            AttendancePolicies.Refusal(-5, Rule(), Rule(), Rule()));
    }

    [Fact]
    public void APercentageOverAHundredIsRefused()
    {
        Assert.Equal(
            AttendancePolicyRefusal.AmountOutOfRange,
            AttendancePolicies.Refusal(
                10,
                Rule(basis: DeductionBasis.PercentOfDailyRate, amount: 101m),
                Rule(),
                Rule()));
    }

    [Fact]
    public void ANegativeAmountIsRefused()
    {
        Assert.Equal(
            AttendancePolicyRefusal.AmountOutOfRange,
            AttendancePolicies.Refusal(10, Rule(), Rule(amount: -1m), Rule()));
    }

    // A disabled rule holding a nonsense amount does not block the save. Refusing
    // because of it would make a policy impossible to turn off once somebody had typed
    // something odd into it.
    [Fact]
    public void ADisabledRuleWithANonsenseAmountIsNotRefused()
    {
        Assert.Equal(
            AttendancePolicyRefusal.None,
            AttendancePolicies.Refusal(
                10,
                Rule(),
                Rule(enabled: false, basis: DeductionBasis.PercentOfDailyRate, amount: 900m),
                Rule()));
    }

    // ── saving presence settings ────────────────────────────────────────────

    private static PresenceCheckSettings Presence(
        int min = 15,
        int max = 30,
        int window = 60,
        int threshold = 2) =>
        new()
        {
            Id = Guid.NewGuid(),
            Enabled = true,
            IntervalMinMinutes = min,
            IntervalMaxMinutes = max,
            ResponseWindowSeconds = window,
            MissThreshold = threshold,
        };

    [Fact]
    public void SoundPresenceSettingsAreAccepted()
    {
        Assert.Equal(AttendancePolicyRefusal.None, AttendancePolicies.Refusal(Presence()));
    }

    // A minimum above the maximum describes no interval at all.
    [Fact]
    public void AnInvertedIntervalIsRefused()
    {
        Assert.Equal(
            AttendancePolicyRefusal.IntervalInverted,
            AttendancePolicies.Refusal(Presence(min: 40, max: 20)));
    }

    // Zero would prompt continuously.
    [Fact]
    public void AnIntervalOfNothingIsRefused()
    {
        Assert.Equal(
            AttendancePolicyRefusal.IntervalTooShort,
            AttendancePolicies.Refusal(Presence(min: 0)));
    }

    // A window of nothing marks every prompt missed the instant it is sent.
    [Fact]
    public void AResponseWindowOfNothingIsRefused()
    {
        Assert.Equal(
            AttendancePolicyRefusal.WindowTooShort,
            AttendancePolicies.Refusal(Presence(window: 0)));
    }

    // A threshold of zero logs somebody inactive for a prompt they have not yet had
    // time to answer.
    [Fact]
    public void AThresholdOfNothingIsRefused()
    {
        Assert.Equal(
            AttendancePolicyRefusal.ThresholdTooLow,
            AttendancePolicies.Refusal(Presence(threshold: 0)));
    }

    // ── prompts ─────────────────────────────────────────────────────────────

    private static PresencePrompt Prompt(string triggeredAt, int window = 60) => new()
    {
        Id = Guid.NewGuid(),
        EmployeeId = Guid.NewGuid(),
        SessionDate = new DateOnly(2026, 6, 30),
        TriggeredAt = DateTimeOffset.Parse(triggeredAt, null),
        ResponseWindowSeconds = window,
    };

    [Fact]
    public void APromptInsideItsWindowHasNotLapsed()
    {
        Assert.False(AttendancePolicies.HasLapsed(
            Prompt("2026-06-30T09:00:00Z"),
            DateTimeOffset.Parse("2026-06-30T09:00:45Z", null)));
    }

    [Fact]
    public void APromptPastItsWindowHasLapsed()
    {
        Assert.True(AttendancePolicies.HasLapsed(
            Prompt("2026-06-30T09:00:00Z"),
            DateTimeOffset.Parse("2026-06-30T09:01:30Z", null)));
    }

    // The window is the one captured when the prompt was sent, not whatever the setting
    // says now. Otherwise shortening it would retroactively mark answered prompts
    // missed — and lengthening it would revive ones already counted.
    [Fact]
    public void APromptUsesTheWindowItWasSentWith()
    {
        PresencePrompt generous = Prompt("2026-06-30T09:00:00Z", window: 600);

        Assert.False(AttendancePolicies.HasLapsed(
            generous, DateTimeOffset.Parse("2026-06-30T09:05:00Z", null)));
    }

    // One that has already been answered cannot lapse, however long ago it was sent.
    [Fact]
    public void AnAnsweredPromptNeverLapses()
    {
        PresencePrompt answered = Prompt("2026-06-30T09:00:00Z");

        answered.Outcome = PresencePromptOutcome.Confirmed;
        answered.RespondedAt = DateTimeOffset.Parse("2026-06-30T09:00:10Z", null);

        Assert.False(AttendancePolicies.HasLapsed(
            answered, DateTimeOffset.Parse("2026-06-30T17:00:00Z", null)));
    }

    // A single missed prompt is not absence. A meeting is not a disappearance.
    [Fact]
    public void OneMissedPromptIsNotAnInactiveRun()
    {
        Assert.False(AttendancePolicies.IsInactiveRun(1, missThreshold: 2));
        Assert.True(AttendancePolicies.IsInactiveRun(2, missThreshold: 2));
        Assert.True(AttendancePolicies.IsInactiveRun(5, missThreshold: 2));
    }
}
