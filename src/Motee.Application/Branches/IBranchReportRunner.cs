namespace Motee.Application.Branches;

// Sending the branch reports that are due, for one company.
//
// Separate from IBranchPerformanceService, which owns the schedules as rows a company
// edits. This owns what happens when one of them comes due, and it runs on a worker with
// no caller behind it.
public interface IBranchReportRunner
{
    // Every schedule due on or before this day, in the company's own clock. Advances
    // each one whether or not anybody turned out to be reachable, so a schedule whose
    // whole list has left does not stay due for ever.
    Task<BranchReportRunResult> SendDueAsync(
        DateOnly today,
        CancellationToken cancellationToken = default);

    // Send now: one schedule, out of turn, because somebody pressed the button.
    //
    // Deliberately does not move NextRunOn. The first of the month is still the first of
    // the month, and a manual send on the 3rd because the 1st failed should not push the
    // next one into February.
    Task<BranchReportRunResult> SendNowAsync(
        Guid scheduleId,
        CancellationToken cancellationToken = default);
}

public sealed record BranchReportRunResult
{
    // Schedules that reached at least one recipient.
    public int Sent { get; init; }

    // Exports queued across all of them, which is one per recipient: four people is four
    // files, each under their own reach, not one file four links point at.
    public int Queued { get; init; }

    // Recipients passed over — no account, no longer in post, no address, or no reach of
    // any branch at all.
    public int Skipped { get; init; }

    // Set by SendNowAsync when the id names nothing here, so the route can answer 404
    // rather than reporting a send of nothing as a success.
    public bool NotFound { get; init; }

    public static BranchReportRunResult Missing() => new() { NotFound = true };
}
