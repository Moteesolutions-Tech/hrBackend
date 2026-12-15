using Motee.Domain.Common;

namespace Motee.Domain.Attendance;

// Two settings the attendance module needs and never had anywhere to keep: what lateness
// costs, and whether a clocked-in employee is asked to confirm they are still working.
//
// Both are one row per tenant. Neither belongs on TenantSettings: that record is read on
// almost every request and these are read by two screens, so folding them in would put a
// deduction band in the hot path of every call in the product.

public enum DeductionBasis
{
    // A fixed amount per instance.
    Flat,

    // A percentage of the day's pay, 0 to 100.
    PercentOfDailyRate,
}

// What one kind of lapse costs. Charged once per instance — one late arrival, one
// absence day, one early departure — rather than per minute, because minutes late are
// not tracked at the timesheet level and a per-minute figure would be invented.
public sealed record DeductionRule
{
    public bool Enabled { get; init; }

    public DeductionBasis Basis { get; init; } = DeductionBasis.Flat;

    public decimal Amount { get; init; }
}

public class AttendanceDeductionPolicy : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    // Minutes of leeway after the scheduled start before a clock-in counts as late.
    public int GraceMinutes { get; set; } = 10;

    // The currency the flat amounts are in. Stored rather than taken from the tenant's
    // country, because a company may set deductions in a currency it does not pay in —
    // and a figure whose currency is assumed is a figure somebody will dispute.
    public string? Currency { get; set; }

    public DeductionRule Late { get; set; } = new();

    public DeductionRule Absence { get; set; } = new();

    public DeductionRule EarlyDeparture { get; set; } = new();

    public Guid? UpdatedByUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public class PresenceCheckSettings : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    // Off until somebody turns it on. Prompting people at random to prove they are at
    // their desk is a decision a company makes deliberately, not a default they
    // inherit.
    public bool Enabled { get; set; }

    // A range rather than a fixed interval, and that is the whole design: a fixed
    // cadence is one an employee learns and is simply present for.
    public int IntervalMinMinutes { get; set; } = 15;

    public int IntervalMaxMinutes { get; set; } = 30;

    // How long they have to answer before a prompt counts as missed.
    public int ResponseWindowSeconds { get; set; } = 60;

    // Consecutive missed prompts before that stretch is logged inactive. More than one,
    // so a single missed prompt — a meeting, a bathroom break — is not recorded as
    // absence.
    public int MissThreshold { get; set; } = 2;

    public bool PauseDuringBreaks { get; set; } = true;

    public Guid? UpdatedByUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

public enum PresencePromptOutcome
{
    // Still waiting. Not yet confirmed and not yet missed, which is a third state the
    // screen has to show rather than guess at.
    Pending,

    Confirmed,
    Missed,
}

// One "are you still there?" prompt.
public class PresencePrompt : ITenantScoped
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public Guid EmployeeId { get; set; }

    // The clock session's day, so a night shift's prompts stay with the shift rather
    // than splitting across midnight.
    public DateOnly SessionDate { get; set; }

    public DateTimeOffset TriggeredAt { get; set; }

    public DateTimeOffset? RespondedAt { get; set; }

    public PresencePromptOutcome Outcome { get; set; } = PresencePromptOutcome.Pending;

    // Captured at trigger time rather than read from settings when judged: a prompt
    // sent under a 60-second window must not become missed because somebody later
    // shortened it to 30.
    public int ResponseWindowSeconds { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

public enum AttendancePolicyRefusal
{
    None,

    // Negative grace is not leeway, it is a penalty for arriving on time.
    GraceNegative,

    // A flat amount below zero, or a percentage outside 0 to 100.
    AmountOutOfRange,

    // A minimum above the maximum, which describes no interval at all.
    IntervalInverted,

    // An interval of zero would prompt continuously; a response window of zero marks
    // every prompt missed the instant it is sent.
    IntervalTooShort,
    WindowTooShort,

    // A threshold of zero logs somebody inactive for a prompt they have not yet had
    // time to answer.
    ThresholdTooLow,
}

public static class AttendancePolicies
{
    // A day cannot sensibly be prompted more often than this, and a window longer than
    // the shortest interval would let two prompts be open at once.
    public const int ShortestIntervalMinutes = 1;
    public const int ShortestWindowSeconds = 10;

    public static AttendancePolicyRefusal Refusal(
        int graceMinutes,
        DeductionRule late,
        DeductionRule absence,
        DeductionRule earlyDeparture)
    {
        if (graceMinutes < 0)
        {
            return AttendancePolicyRefusal.GraceNegative;
        }

        foreach (DeductionRule rule in new[] { late, absence, earlyDeparture })
        {
            if (Invalid(rule))
            {
                return AttendancePolicyRefusal.AmountOutOfRange;
            }
        }

        return AttendancePolicyRefusal.None;
    }

    // Only a rule that is on has to make sense. A disabled rule holding a stale amount
    // is somebody's previous setting, and refusing to save because of it would make a
    // policy impossible to turn off.
    private static bool Invalid(DeductionRule rule) =>
        rule.Enabled
        && (rule.Amount < 0
            || (rule.Basis == DeductionBasis.PercentOfDailyRate && rule.Amount > 100));

    public static AttendancePolicyRefusal Refusal(PresenceCheckSettings settings)
    {
        if (settings.IntervalMinMinutes < ShortestIntervalMinutes
            || settings.IntervalMaxMinutes < ShortestIntervalMinutes)
        {
            return AttendancePolicyRefusal.IntervalTooShort;
        }

        if (settings.IntervalMinMinutes > settings.IntervalMaxMinutes)
        {
            return AttendancePolicyRefusal.IntervalInverted;
        }

        if (settings.ResponseWindowSeconds < ShortestWindowSeconds)
        {
            return AttendancePolicyRefusal.WindowTooShort;
        }

        return settings.MissThreshold < 1
            ? AttendancePolicyRefusal.ThresholdTooLow
            : AttendancePolicyRefusal.None;
    }

    // What one lapse costs, given the day's pay.
    //
    // Zero for a rule that is off, which is different from a rule set to zero: both
    // cost nothing today, and only one of them will cost something if somebody edits
    // the amount.
    public static decimal Deduction(DeductionRule rule, decimal dailyRate) =>
        !rule.Enabled
            ? 0m
            : rule.Basis == DeductionBasis.Flat
                ? Math.Max(0m, rule.Amount)
                : Math.Round(Math.Max(0m, dailyRate) * Math.Clamp(rule.Amount, 0m, 100m) / 100m, 2);

    // Whether a clock-in is late, given the schedule and the grace.
    //
    // The grace is leeway, so the first minute past it is late and the grace minute
    // itself is not: nine minutes' grace means nine minutes are forgiven.
    public static bool IsLate(TimeOnly scheduledStart, TimeOnly clockedIn, int graceMinutes) =>
        clockedIn > scheduledStart.AddMinutes(Math.Max(0, graceMinutes));

    // Whether a prompt nobody answered has run out of time.
    public static bool HasLapsed(PresencePrompt prompt, DateTimeOffset asAt) =>
        prompt.Outcome == PresencePromptOutcome.Pending
        && prompt.RespondedAt is null
        && asAt > prompt.TriggeredAt.AddSeconds(Math.Max(0, prompt.ResponseWindowSeconds));

    // Whether a run of missed prompts is long enough to log as inactive.
    public static bool IsInactiveRun(int consecutiveMissed, int missThreshold) =>
        consecutiveMissed >= Math.Max(1, missThreshold);

    // When the next prompt falls due, counting from the last one — or from clocking
    // in, for the first of a stretch.
    //
    // Drawn from the range rather than fixed, because that range is the whole point:
    // a cadence an employee can learn is one they are simply present for. Drawn from
    // a seed rather than at random, because the sweep asks this every minute and the
    // answer has to be the same each time. Re-rolling per call would turn "due" into
    // a coin toss on every tick — a different policy, and a far noisier one, that
    // nobody chose.
    //
    // The seed is the previous prompt, or the attendance record for the first, so a
    // stretch keeps one due time without storing it alongside the prompt.
    public static DateTimeOffset NextPromptDueAt(
        PresenceCheckSettings settings,
        DateTimeOffset since,
        Guid seed)
    {
        // Read either way round. The table forbids an inverted range, so this is not
        // correcting for real data — it is so that a pure function given nonsense
        // returns an interval rather than counting backwards from a negative span.
        int low = Math.Max(1, Math.Min(settings.IntervalMinMinutes, settings.IntervalMaxMinutes));
        int high = Math.Max(low, Math.Max(settings.IntervalMinMinutes, settings.IntervalMaxMinutes));

        Span<byte> bytes = stackalloc byte[16];
        seed.TryWriteBytes(bytes);

        // Taken from the bytes rather than GetHashCode, which is only promised to be
        // stable within one run of the process. This has to agree across restarts and
        // across the two workers that might both sweep the same minute.
        uint draw = BitConverter.ToUInt32(bytes[..4]) ^ BitConverter.ToUInt32(bytes[12..]);

        return since.AddMinutes(low + (draw % (uint)(high - low + 1)));
    }
}
