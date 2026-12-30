using Motee.Domain.Authorization;
using Motee.Domain.Branches;

namespace Motee.Application.Branches;

// What a queued branch report carries, stored as JSON on the export job.
//
// The same reasoning as ReportExportFilters, and the same trap. A scheduled report runs
// on a worker hours after anybody asked, with no signed-in user to resolve a permission
// against — so the scope is resolved per recipient when the send is queued and travels
// with the job. Run unscoped, a branch manager's monthly summary quietly contains every
// branch in the company; run with nothing, it is an empty file.
//
// The viewer's employee id travels too, because DataScope.NeedsHolder is true for
// OwnBranch and OwnDepartment, and those mean nothing without knowing whose branch.
public sealed record BranchReportExportFilters
{
    // Empty means every branch this recipient reaches, which is the screen's own wording
    // and not the same as none.
    public IReadOnlyList<Guid> BranchIds { get; init; } = [];

    public required IReadOnlyList<BranchKpi> Kpis { get; init; }

    public BranchReportFormat Format { get; init; } = BranchReportFormat.Xlsx;

    // The window the figures cover, in the company's own days.
    public required DateOnly From { get; init; }

    public required DateOnly To { get; init; }

    // "1–7 December 2026", as the report itself puts it. Built when the send is queued
    // so the file and the delivery log cannot disagree about the period.
    public required string PeriodLabel { get; init; }

    public required DataScope Scope { get; init; }

    public Guid? ViewerEmployeeId { get; init; }
}
