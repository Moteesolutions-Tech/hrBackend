using Motee.Domain.Branches;

namespace Motee.Application.Branches;

// The branch performance settings a company owns, and its scheduled reports.
//
// Deliberately not the indicators themselves. The ten KPIs are computed from records the
// product already holds, by one engine, and that engine lives on the frontend — see the
// note on BranchReportSendRequest for what that means for a scheduled send, which is the
// one part of C13 still open.
public interface IBranchPerformanceService
{
    Task<BranchPerformanceSettingsDto> SettingsAsync(CancellationToken cancellationToken = default);

    Task<BranchPerformanceResult> SaveSettingsAsync(
        BranchPerformanceSettingsRequest request,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BranchReportScheduleDto>> SchedulesAsync(
        CancellationToken cancellationToken = default);

    Task<BranchReportScheduleDto?> ScheduleAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    // Null id creates. One method rather than two, because every rule the create applies
    // the edit applies as well, and the screen posts the whole schedule either way.
    Task<BranchReportResult> SaveScheduleAsync(
        Guid? id,
        BranchReportScheduleRequest request,
        CancellationToken cancellationToken = default);

    // Pausing and resuming. Its own method rather than a field on the save, because the
    // panel's switch is one click and reposting the whole schedule to flip a boolean
    // invites a stale form overwriting an edit somebody else made meanwhile.
    //
    // Resuming also moves the next run forward. A report paused in January and switched
    // back on in March is due on a date months past, which would otherwise fire on the
    // next sweep and send a January period in March.
    Task<BranchReportResult> SetScheduleActiveAsync(
        Guid id,
        bool isActive,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteScheduleAsync(Guid id, CancellationToken cancellationToken = default);

    // The log of what was sent, newest first. Append-only: this is a record of something
    // that happened, so there is no update and no delete.
    Task<IReadOnlyList<BranchReportDeliveryDto>> DeliveriesAsync(
        Guid? scheduleId = null,
        CancellationToken cancellationToken = default);
}

public sealed record BranchPerformanceSettingsDto
{
    // Every indicator with the target in force, product defaults included, so the screen
    // never has to know which were saved and which were not.
    public required IReadOnlyDictionary<BranchKpi, decimal> Targets { get; init; }

    public required IReadOnlyList<BranchKpi> ScoreKpis { get; init; }

    public DateTimeOffset? UpdatedAt { get; init; }
}

public sealed record BranchPerformanceSettingsRequest
{
    // Partial by design: a screen that changes one target posts one target. Omitted
    // indicators keep the target they had rather than reverting to the default, which is
    // what a null would otherwise mean.
    public IReadOnlyDictionary<BranchKpi, decimal>? Targets { get; init; }

    public IReadOnlyList<BranchKpi>? ScoreKpis { get; init; }
}

public sealed record BranchReportRecipientDto
{
    public Guid? EmployeeId { get; init; }

    public required string Name { get; init; }

    public string? Email { get; init; }

    // False once an employee recipient has left or lost their account, so the panel can
    // say the report will not reach them before the first of the month says it for them.
    // Always true for a typed address: there is no account to lose.
    public bool CanReceive { get; init; }
}

public sealed record BranchReportScheduleDto
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }

    public BranchReportFrequency Frequency { get; init; }

    public BranchReportWeekday Weekday { get; init; }

    public TimeOnly SendAt { get; init; }

    public required IReadOnlyList<Guid> BranchIds { get; init; }

    public required IReadOnlyList<BranchKpi> Kpis { get; init; }

    public BranchReportFormat Format { get; init; }

    public bool IsActive { get; init; }

    public required IReadOnlyList<BranchReportRecipientDto> Recipients { get; init; }

    public DateOnly NextRunOn { get; init; }

    public DateTimeOffset? LastSentAt { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public string? CreatedBy { get; init; }
}

public sealed record BranchReportScheduleRequest
{
    public required string Name { get; init; }

    public BranchReportFrequency Frequency { get; init; }

    public BranchReportWeekday Weekday { get; init; } = BranchReportWeekday.Monday;

    public TimeOnly SendAt { get; init; } = new(7, 0);

    // Empty means every branch the recipient may see. Kept distinct from "no branches",
    // which would be an empty report.
    public IReadOnlyList<Guid> BranchIds { get; init; } = [];

    public IReadOnlyList<BranchKpi> Kpis { get; init; } = [];

    public BranchReportFormat Format { get; init; } = BranchReportFormat.Xlsx;

    public bool IsActive { get; init; } = true;

    public IReadOnlyList<BranchReportRecipientRequest> Recipients { get; init; } = [];
}

public sealed record BranchReportRecipientRequest
{
    // One or the other. An employee id means the file goes under their own reach; an
    // address means a single-use expiring link, because there is no account to sign in to.
    public Guid? EmployeeId { get; init; }

    public string? Name { get; init; }

    public string? Email { get; init; }
}

public sealed record BranchReportDeliveryDto
{
    public required Guid Id { get; init; }

    public required Guid ScheduleId { get; init; }

    public required string ScheduleName { get; init; }

    public DateTimeOffset SentAt { get; init; }

    public required IReadOnlyList<string> Recipients { get; init; }

    public required string PeriodLabel { get; init; }

    public int BranchCount { get; init; }

    public string? Summary { get; init; }

    public BranchReportTrigger Trigger { get; init; }
}

public sealed record BranchPerformanceResult
{
    public required BranchReportRefusal Refusal { get; init; }

    public BranchPerformanceSettingsDto? Settings { get; init; }

    // The indicator a refusal is about, where naming one helps.
    public BranchKpi? Offending { get; init; }

    public bool Succeeded => Refusal == BranchReportRefusal.None;

    public static BranchPerformanceResult Failed(
        BranchReportRefusal refusal, BranchKpi? offending = null) =>
        new() { Refusal = refusal, Offending = offending };

    public static BranchPerformanceResult Ok(BranchPerformanceSettingsDto settings) =>
        new() { Refusal = BranchReportRefusal.None, Settings = settings };
}

public sealed record BranchReportResult
{
    public required BranchReportRefusal Refusal { get; init; }

    public BranchReportScheduleDto? Schedule { get; init; }

    // The recipient or branch a refusal is about, so the panel can point at the row
    // rather than saying the schedule is wrong somewhere.
    public string? Offending { get; init; }

    public bool Succeeded => Refusal == BranchReportRefusal.None;

    public static BranchReportResult Failed(
        BranchReportRefusal refusal, string? offending = null) =>
        new() { Refusal = refusal, Offending = offending };

    public static BranchReportResult Ok(BranchReportScheduleDto schedule) =>
        new() { Refusal = BranchReportRefusal.None, Schedule = schedule };
}
