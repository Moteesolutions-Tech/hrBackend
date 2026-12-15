using Motee.Domain.Attendance;

namespace Motee.Tests.Unit;

// When the next "are you still there?" prompt falls due.
//
// The settings have carried an interval range since the feature was built, and
// nothing ever read it: no code outside a test has ever created a PresencePrompt.
// The screen that shows a prompt and the endpoint that answers one both shipped,
// so the feature looks finished and has never once fired.
//
// The range is the design — a fixed cadence is one an employee learns and is
// simply present for — so the interval is drawn from it rather than fixed, and
// drawn from a seed so that asking twice gives the same answer. A due time that
// re-rolled on each sweep would be a coin toss every minute, which is a different
// policy and a much noisier one.
//
// Written before the schedule existed.
public class PresencePromptScheduleTests
{
    private static PresenceCheckSettings Settings(int min = 15, int max = 30) => new()
    {
        Enabled = true,
        IntervalMinMinutes = min,
        IntervalMaxMinutes = max,
        ResponseWindowSeconds = 60,
        MissThreshold = 2,
    };

    private static readonly DateTimeOffset Since = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TheIntervalStaysInsideTheRange()
    {
        // Every seed, not a sample: a draw that escapes the range on one guid in a
        // thousand is the kind of thing that shows up as one company complaining.
        foreach (int _ in Enumerable.Range(0, 2000))
        {
            DateTimeOffset due = AttendancePolicies.NextPromptDueAt(
                Settings(), Since, Guid.NewGuid());

            Assert.InRange(due, Since.AddMinutes(15), Since.AddMinutes(30));
        }
    }

    // The point of asking twice. The sweep runs every minute and must not move the
    // goalposts between ticks.
    [Fact]
    public void TheSameSeedAlwaysGivesTheSameDueTime()
    {
        Guid seed = Guid.NewGuid();

        Assert.Equal(
            AttendancePolicies.NextPromptDueAt(Settings(), Since, seed),
            AttendancePolicies.NextPromptDueAt(Settings(), Since, seed));
    }

    // And the point of the range: two people clocked in at the same minute are not
    // prompted at the same minute.
    [Fact]
    public void DifferentSeedsSpreadAcrossTheRange()
    {
        HashSet<DateTimeOffset> due =
        [
            .. Enumerable.Range(0, 300)
                .Select(_ => AttendancePolicies.NextPromptDueAt(Settings(), Since, Guid.NewGuid())),
        ];

        // Sixteen minutes are available; a draw stuck on one value would be a fixed
        // cadence wearing a range's clothes.
        Assert.True(due.Count > 8, $"only {due.Count} distinct due times");
    }

    [Fact]
    public void AFixedRangeIsHonouredExactly()
    {
        Assert.Equal(
            Since.AddMinutes(20),
            AttendancePolicies.NextPromptDueAt(Settings(20, 20), Since, Guid.NewGuid()));
    }

    // Not a case the table allows — ck_presence_check_interval forbids it. Here
    // because a pure function should return an interval for whatever it is handed
    // rather than count backwards across a negative span.
    [Fact]
    public void AnInvertedRangeIsReadTheWayRound()
    {
        DateTimeOffset due = AttendancePolicies.NextPromptDueAt(
            Settings(30, 15), Since, Guid.NewGuid());

        Assert.InRange(due, Since.AddMinutes(15), Since.AddMinutes(30));
    }
}
