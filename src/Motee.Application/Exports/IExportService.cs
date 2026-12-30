using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Exports;
using Motee.Domain.Organisation;

namespace Motee.Application.Exports;

public interface IExportService
{
    Task<ExportJobDto> RequestEmployeeExportAsync(
        EmployeeExportFilters filters,
        CancellationToken cancellationToken = default);

    // A report export, queued the same way and collected through the same /exports
    // reads. Reusing that machinery rather than inventing a second one is most of why
    // this endpoint is small: the queue, the retention, the signed link, the email and
    // the listing all already exist and all already scope to the requester.
    //
    // The filters carry an already-resolved data scope, because the worker that runs
    // this has no user to resolve one from. See ReportExportFilters.
    Task<ExportJobDto> RequestReportExportAsync(
        Reports.ReportExportFilters filters,
        CancellationToken cancellationToken = default);

    // The same thing for a scheduled delivery, where there is no caller to read a user
    // and an email address from — the job runs on a worker hours after anybody asked.
    //
    // The recipient is passed rather than resolved, and it is the recipient, not whoever
    // built the schedule: the export is theirs, it lands in their /exports/mine, and the
    // link that reaches them opens only for them.
    Task<ExportJobDto> RequestScheduledReportExportAsync(
        Reports.ReportExportFilters filters,
        ScheduledExportFor recipient,
        CancellationToken cancellationToken = default);

    // A branch KPI summary, queued the same way and collected the same way.
    //
    // A separate entry point rather than a dataset on the report catalogue, because the
    // figures are not rows of a table somebody could have filtered: they are ten derived
    // indicators per branch, computed by the figures engine from attendance, tasks,
    // tickets and cases at once.
    //
    // The recipient may have no account at all — a regional owner, a franchisee — and
    // that is allowed here where C8 refuses it. Their job carries no delivery id, so the
    // finished-export mail sends them the signed storage link instead of an app link
    // they could not sign in to.
    Task<ExportJobDto> RequestBranchReportExportAsync(
        Branches.BranchReportExportFilters filters,
        ScheduledExportFor recipient,
        CancellationToken cancellationToken = default);

    Task<ExportJobDto?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    // The caller's own exports, newest first.
    //
    // Needed because an export was reachable only by the id the request returned: a
    // refresh lost the download, and anything handing back a job id — a report export,
    // say — was unreachable the moment the tab reloaded.
    //
    // Scoped to the requester rather than the tenant, like every other read here. An
    // export carries the filters it was run with and a file of everybody it matched,
    // so one person's download is not another's to list.
    Task<IReadOnlyList<ExportJobDto>> MineAsync(CancellationToken cancellationToken = default);

    // A fresh signed link for a caller who is still signed in. The emailed one
    // expires; this is how they get another without re-running the export.
    Task<ExportLink?> CreateLinkAsync(Guid id, CancellationToken cancellationToken = default);
}

// Runs on the background worker. Separate from IExportService so the enqueue path
// and the execution path cannot be confused for each other.
public interface IExportRunner
{
    Task RunAsync(Guid exportId, CancellationToken cancellationToken = default);
}

// Who a scheduled export belongs to.
//
// Everything a request would normally supply and a worker cannot: which account the export
// is filed under, where the mail goes, and which delivery produced it. The user id is what
// makes the download theirs alone — /exports reads scope to RequestedByUserId — so a
// delivery to four people is four jobs, not one file four links point at.
public sealed record ScheduledExportFor
{
    // Null only for a recipient with no account — a branch report to an outside address.
    // It is what decides which mail goes out: a job with a delivery id gets a link into
    // the app that has to be signed in to, and a job without one gets a signed link
    // straight to storage, because there is nothing for an outsider to sign in to.
    public Guid? DeliveryId { get; init; }

    // Copied onto the job rather than read back through the delivery, because an export
    // is kept for a week and a report can be renamed or deleted in that time.
    public required string ReportName { get; init; }

    // Null for the same recipient. /exports reads scope to this, so a job with no user
    // appears on nobody's list — which is right: there is no account it belongs to.
    public Guid? UserId { get; init; }

    public required string Email { get; init; }
}

// The filters, not a query. Scope and viewer are captured at request time and
// replayed, so the job cannot widen what the requester was allowed to see.
public sealed record EmployeeExportFilters
{
    // Serialised into the job row and replayed on the worker, so the whole reach has
    // to survive the round trip — including the departments a named scope covers.
    public required DataScope Scope { get; init; }

    public Guid? ViewerEmployeeId { get; init; }

    public string? Search { get; init; }

    public Guid? DepartmentId { get; init; }

    public EmployeeStatus? Status { get; init; }

    public EmploymentType? EmploymentType { get; init; }

    public WorkMode? WorkMode { get; init; }

    public DateOnly? StartedFrom { get; init; }

    public DateOnly? StartedTo { get; init; }

    // Which columns to write. Empty means every column — the caller opts in to a
    // narrower file rather than the server deciding for them.
    public IReadOnlyList<string>? Columns { get; init; }
}

public sealed record ExportJobDto
{
    public required Guid Id { get; init; }

    public required ExportStatus Status { get; init; }

    public required string Kind { get; init; }

    public int RowCount { get; init; }

    public string? FileName { get; init; }

    public string? Error { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }
}

// What a column picker needs: the key to send back, and what to call it on screen.
// The value function stays server-side.
public sealed record ExportColumnDto
{
    public required string Key { get; init; }

    public required string Label { get; init; }
}

public sealed record ExportLink
{
    public required string Url { get; init; }

    public required string FileName { get; init; }

    // When the link stops working — not when the export is deleted.
    public required DateTimeOffset LinkExpiresAt { get; init; }
}
