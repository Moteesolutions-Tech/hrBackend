namespace Motee.Application.Reports;

// Sending the reports that are due, for one company.
//
// Separate from IReportService because nothing here has a caller. The service's every
// method resolves permissions from the signed-in user; this runs on a background worker
// hours later and resolves them per *recipient* instead — which is the whole feature, and
// the reason it could not simply be another method alongside the rest.
public interface IReportDeliveryRunner
{
    // today is the company's own day, passed in rather than read from a clock, because the
    // caller is a per-tenant loop that already knows which day it is where this company
    // is. See OnboardingDayJob for the same shape and the same reasoning.
    Task<ReportDeliveryRunResult> SendDueAsync(
        DateOnly today,
        CancellationToken cancellationToken = default);
}

public sealed record ReportDeliveryRunResult
{
    // Schedules that came due and were advanced.
    public int Delivered { get; init; }

    // Exports queued across all of them — one per recipient, not one per delivery.
    public int Queued { get; init; }

    // Recipients who were skipped: no account, left the company, or no longer permitted
    // to read the dataset at all. Counted rather than failed, because one person losing
    // access must not stop the other five receiving the report — but counted loudly,
    // because a schedule quietly reaching half its list is the failure nobody sees.
    public int Skipped { get; init; }
}
